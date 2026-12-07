using System;
using System.Runtime.InteropServices;
using SubMonitorSleeper.Native;

namespace SubMonitorSleeper.Services
{
    /// <summary>
    /// シャットダウン・再起動・サインアウトを知らせる WM_QUERYENDSESSION / WM_ENDSESSION を受け取る。
    /// これらは「トップレベルの窓」にしか届かず、ホットキー用のメッセージ専用窓（HWND_MESSAGE）には来ないので、
    /// 画面に出さないトップレベル窓を UI スレッドに 1 つ作って受ける。
    /// MainWindow の WndProc は差し替えない（WinUI の再描画が壊れるため。トレイ・ホットキーと同じ方針）。
    /// </summary>
    public sealed class SessionEndWatcher : IDisposable
    {
        private const string WindowClassName = "SubMonitorSleeper_SessionEndWindow_v1";

        // ウィンドウ手続きの delegate は Win32 側から呼ばれ続けるので、GC に回収されないよう static で持ち続ける
        private static readonly NativeMethods.WndProc StaticWndProc = WindowProc;
        private static bool _classRegistered;

        // 窓は 1 つだけ作る前提なので、WindowProc から呼び先を引くのは static の 1 つで足りる
        private static SessionEndWatcher? _instance;

        private IntPtr _hwnd;

        /// <summary>
        /// 終了してよいかを聞かれた（UI スレッドで同期的に呼ばれる）。ここで処理を終えてから戻ること。
        /// 戻った後はいつプロセスが止められてもおかしくない。
        /// </summary>
        public event Action? SessionEnding;

        /// <summary>終了が取り消された（他のアプリが止めた・ユーザーがキャンセルした）。UI スレッドで呼ばれる。</summary>
        public event Action? SessionEndCancelled;

        /// <summary>UI スレッドで作ること（窓は作ったスレッドのメッセージループで動くため）。</summary>
        public SessionEndWatcher()
        {
            IntPtr hInstance = NativeMethods.GetModuleHandle(IntPtr.Zero);
            EnsureClassRegistered(hInstance);

            // 親なし（= トップレベル）・WS_VISIBLE なし（= 画面に出ない）で作る。
            // WS_EX_TOOLWINDOW はタスクバー・Alt+Tab に出さない指定（非表示のままだが念のため付ける）
            _hwnd = NativeMethods.CreateWindowExW(
                (uint)NativeMethods.WS_EX_TOOLWINDOW, WindowClassName, string.Empty, 0,
                0, 0, 0, 0,
                IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
                throw new InvalidOperationException($"CreateWindowEx failed: {Marshal.GetLastWin32Error()}");

            _instance = this;
        }

        private static void EnsureClassRegistered(IntPtr hInstance)
        {
            if (_classRegistered)
                return;

            var wc = new NativeMethods.WNDCLASSW
            {
                lpfnWndProc = StaticWndProc,
                hInstance = hInstance,
                lpszClassName = WindowClassName
            };

            if (NativeMethods.RegisterClassW(ref wc) == 0)
            {
                int error = Marshal.GetLastWin32Error();
                if (error != NativeMethods.ERROR_CLASS_ALREADY_EXISTS)
                    throw new InvalidOperationException($"RegisterClass failed: {error}");
            }

            _classRegistered = true;
        }

        private static IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            SessionEndWatcher? watcher = _instance;
            if (watcher != null && hWnd == watcher._hwnd)
            {
                if (msg == NativeMethods.WM_QUERYENDSESSION)
                {
                    // WM_ENDSESSION を待たずにここで処理する。WM_ENDSESSION の後はすぐにプロセスが止められることがあり、
                    // モニターへの命令（数百 ms）が間に合わない場合があるため
                    try
                    {
                        watcher.SessionEnding?.Invoke();
                    }
                    catch
                    {
                        // 例外で終了を妨げない
                    }

                    // TRUE（1）= 終了してよい。このアプリは終了を止めない
                    return new IntPtr(1);
                }

                if (msg == NativeMethods.WM_ENDSESSION)
                {
                    // wParam = FALSE は「終了が取り消された」。続けて常駐するので元に戻してもらう
                    if (wParam == IntPtr.Zero)
                    {
                        try
                        {
                            watcher.SessionEndCancelled?.Invoke();
                        }
                        catch
                        {
                        }
                    }

                    return IntPtr.Zero;
                }
            }

            return NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        public void Dispose()
        {
            if (_hwnd == IntPtr.Zero)
                return;

            if (_instance == this)
                _instance = null;
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }
}
