using System;
using System.Collections.Generic;
using System.Threading;
using SubMonitorSleeper.Native;

namespace SubMonitorSleeper.Services
{
    /// <summary>サブが消えている理由。</summary>
    public enum SubOffKind
    {
        /// <summary>点灯中（このアプリは消していない）。</summary>
        None,

        /// <summary>「使っていない」判定で自動的に消した。</summary>
        Auto,

        /// <summary>トレイ・ホットキー・テスト消灯など、ユーザーの操作で消した。</summary>
        Manual
    }

    /// <summary>点灯を頼む理由。</summary>
    public enum WakeReason
    {
        /// <summary>消灯中にカーソルがそのモニターへ入った。</summary>
        CursorEntered,

        /// <summary>自動で消した後に、サブ上へウィンドウが現れた（サブだけ）。</summary>
        WindowAppeared
    }

    /// <summary>判定する枠 1 つ分の状態（サブ / メイン）。</summary>
    /// <param name="Slot">サブかメインか（判定の条件が違う）。</param>
    /// <param name="Target">対象モニターの指定。</param>
    /// <param name="OffKind">今その枠が消えている理由（None なら点灯中）。</param>
    /// <param name="SuppressedUntilTick">この時刻（Environment.TickCount64）までは自動消灯しない（手動点灯後の猶予）。</param>
    public readonly record struct SlotContext(
        MonitorSlot Slot,
        MonitorTarget Target,
        SubOffKind OffKind,
        long SuppressedUntilTick);

    /// <summary>判定に使うアプリ側の状態（ポーリングのたびに AppRuntime から受け取るスナップショット）。</summary>
    /// <param name="Slots">今判定する枠（サブだけ / メインだけ / 両方）。</param>
    /// <param name="IsAutoPaused">トレイの「一時停止」中、または D6 失敗で止めている。</param>
    /// <param name="AutoOffSeconds">待ち時間の設定（-1 = Windows の設定に従う、0 = 自動で消さない、それ以外は秒）。</param>
    public readonly record struct IdleContext(
        IReadOnlyList<SlotContext> Slots,
        bool IsAutoPaused,
        int AutoOffSeconds);

    /// <summary>
    /// 一定間隔でモニターの「使っていない」状態を調べ、自動消灯・点灯を AppRuntime に頼む。
    /// サブ: ①サブ上にアプリのウィンドウが 1 つもない ②カーソルがサブ上にない、の両方が待ち時間だけ続いた状態。
    /// メイン: カーソルがメイン上にない状態が待ち時間だけ続いた状態（メインには最大化したアプリなどが
    /// ほぼ常にあり、ウィンドウを条件にすると消えないため、ウィンドウは見ない）。
    /// 両方を対象にしたときは、枠ごとに別々に数えて別々に消す。
    /// 実際の DDC 送信はしない（判断だけ）。コールバックはバックグラウンドスレッドから呼ばれる。
    /// </summary>
    public sealed class IdleMonitor : IDisposable
    {
        /// <summary>枠の数（MonitorSlot の値を添字にして、枠ごとの状態を配列で持つ）。</summary>
        private const int SlotCount = 2;

        private readonly Func<IdleContext> _getContext;
        private readonly Action<MonitorSlot> _requestAutoOff;
        private readonly Action<MonitorSlot, WakeReason> _requestWake;
        private readonly Timer _timer;

        // 前回の判定がまだ終わっていなければ次の回を飛ばす（EnumWindows が遅いときに処理が積み重ならないように）
        private int _busy;

        /// <summary>枠ごとの「条件を満たし始めた時刻」（TickCount64）。0 は「満たしていない」。</summary>
        private readonly long[] _conditionsMetSinceTick = new long[SlotCount];

        /// <summary>枠ごとの「前回カーソルがそのモニター上にあったか」（null は未確定）。「外 → 中」の変化だけで点灯するため。</summary>
        private readonly bool?[] _previousCursorOn = new bool?[SlotCount];

        private PowerTimeout _timeout;
        private long _timeoutReadTick;
        private volatile bool _disposed;

        public IdleMonitor(Func<IdleContext> getContext, Action<MonitorSlot> requestAutoOff, Action<MonitorSlot, WakeReason> requestWake)
        {
            _getContext = getContext;
            _requestAutoOff = requestAutoOff;
            _requestWake = requestWake;

            _timeout = PowerTimeoutReader.Read();
            _timeoutReadTick = Environment.TickCount64;

            _timer = new Timer(_ => Tick(), null, AppConstants.PollIntervalMs, AppConstants.PollIntervalMs);
        }

        /// <summary>
        /// すべての枠の「使っていない」の経過時間を最初から数え直す（スリープ復帰・一時停止の解除・設定変更の後など）。
        /// どのスレッドから呼んでもよい。
        /// </summary>
        public void ResetIdleCount()
        {
            for (int i = 0; i < SlotCount; i++)
                Interlocked.Exchange(ref _conditionsMetSinceTick[i], 0);
        }

        /// <summary>1 つの枠だけ数え直す（その枠を消した・点けた後）。どのスレッドから呼んでもよい。</summary>
        public void ResetIdleCount(MonitorSlot slot) => Interlocked.Exchange(ref _conditionsMetSinceTick[(int)slot], 0);

        private void Tick()
        {
            if (_disposed || Interlocked.Exchange(ref _busy, 1) != 0)
                return;

            try
            {
                TickCore();
            }
            catch (Exception ex)
            {
                // 1 回の失敗で監視が止まらないよう、ここで受け止めて次の回に任せる
                System.Diagnostics.Debug.WriteLine($"IdleMonitor tick failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
            }
        }

        private void TickCore()
        {
            long now = Environment.TickCount64;

            // 電源設定の変更・AC/バッテリーの切替に追従するため、一定間隔で読み直す
            if (now - _timeoutReadTick >= AppConstants.PowerTimeoutRefreshSeconds * 1000L)
            {
                _timeout = PowerTimeoutReader.Read();
                _timeoutReadTick = now;
            }

            IdleContext context = _getContext();

            // 待ち時間: 「Windows の設定に従う」（負の値）なら電源プランの値、それ以外は設定の秒数（0 は自動で消さない）
            long waitSeconds = context.AutoOffSeconds < 0 ? _timeout.Seconds : context.AutoOffSeconds;

            // カーソル位置は全部の枠で共通なので 1 回だけ読む。消灯中も Windows の画面構成は「拡張」のままなので判定できる
            bool hasCursor = NativeMethods.GetCursorPos(out NativeMethods.POINT point);
            IntPtr cursorMonitor = hasCursor
                ? NativeMethods.MonitorFromPoint(point, NativeMethods.MONITOR_DEFAULTTONULL)
                : IntPtr.Zero;

            // 今回判定しない枠（対象から外れた枠）は状態を消しておく。あとで対象に戻したとき、古い「前回の位置」で誤って点灯しないため
            Span<bool> active = stackalloc bool[SlotCount];
            foreach (SlotContext slot in context.Slots)
                active[(int)slot.Slot] = true;
            for (int i = 0; i < SlotCount; i++)
            {
                if (!active[i])
                {
                    ResetIdleCount((MonitorSlot)i);
                    _previousCursorOn[i] = null;
                }
            }

            foreach (SlotContext slot in context.Slots)
                TickSlot(slot, context.IsAutoPaused, waitSeconds, cursorMonitor, now);
        }

        /// <summary>枠 1 つ分の判定。</summary>
        private void TickSlot(SlotContext slot, bool isAutoPaused, long waitSeconds, IntPtr cursorMonitor, long now)
        {
            int index = (int)slot.Slot;

            // 対象モニターが無い（未接続・指定したモニターが外れている）ときは何も判断しない
            MonitorInfo? target = slot.Target.Resolve();
            if (target == null)
            {
                ResetIdleCount(slot.Slot);
                _previousCursorOn[index] = null;
                return;
            }

            bool cursorOn = cursorMonitor != IntPtr.Zero && cursorMonitor == target.HMonitor;

            // ウィンドウの有無はサブだけの条件。メインは見ない（EnumWindows も省ける）
            bool windowOn = slot.Slot == MonitorSlot.Sub && WindowPresenceChecker.HasAppWindowOn(target.Bounds);

            bool? previousCursorOn = _previousCursorOn[index];
            _previousCursorOn[index] = cursorOn;

            if (slot.OffKind != SubOffKind.None)
            {
                // 消灯中は「使っていない時間」を数えない
                ResetIdleCount(slot.Slot);

                // カーソル進入: 前回は外・今回は中のときだけ。消した瞬間にカーソルがそこにあっても、すぐ点き直さないため
                if (cursorOn && previousCursorOn == false)
                {
                    _requestWake(slot.Slot, WakeReason.CursorEntered);
                    return;
                }

                // 自動で消した後にウィンドウが現れた（アプリがサブで開いた・移動してきた）。手動で消したときは点けない
                if (slot.OffKind == SubOffKind.Auto && windowOn)
                    _requestWake(slot.Slot, WakeReason.WindowAppeared);

                return;
            }

            // 自動消灯しない状況では、経過時間を数え直すだけにする
            bool blocked = isAutoPaused
                || now < slot.SuppressedUntilTick
                || waitSeconds <= 0          // 待ち時間が「なし」なら自動消灯しない
                || cursorOn
                || windowOn;

            if (blocked)
            {
                ResetIdleCount(slot.Slot);
                return;
            }

            // 条件を満たし始めた時刻を記録し、待ち時間だけ続いたら自動消灯を頼む
            long since = Interlocked.CompareExchange(ref _conditionsMetSinceTick[index], now, 0);
            if (since == 0)
                return;

            if (now - since >= waitSeconds * 1000L)
            {
                ResetIdleCount(slot.Slot);
                _requestAutoOff(slot.Slot);
            }
        }

        public void Dispose()
        {
            _disposed = true;
            _timer.Dispose();
        }
    }
}
