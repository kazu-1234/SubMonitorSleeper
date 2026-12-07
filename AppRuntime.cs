// v1.2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using SubMonitorSleeper.Services;
using WinUiShared;

namespace SubMonitorSleeper
{
    /// <summary>
    /// プロセス寿命を管理する常駐オブジェクト。共通処理（二重起動・トレイ・復帰監視・終了の一本化）は
    /// WinUiShared.AppRuntimeBase にあり、ここにはこのアプリ固有の部分だけを書く。
    /// 固有部分: モニター（サブ / メイン / 両方）の D6 消灯・点灯、自動判定（IdleMonitor）、ホットキー、
    /// トレイの「今すぐ消す / 今すぐ点ける / 一時停止」、終了・シャットダウン・クラッシュ・スリープ復帰・ロック解除時の点灯への復旧。
    /// </summary>
    public sealed class AppRuntime : AppRuntimeBase, ISubMonitorControl
    {
        /// <summary>起動時のホットキー登録失敗を通知するまでの待ち時間（トレイと「常駐準備完了」通知が出た後にする）。</summary>
        private const int StartupHotkeyFailureNoticeDelayMs = 7000;

        /// <summary>全部の枠（起動時の復旧・終了時の点灯は、今の対象に関係なく消したままの枠をすべて戻す）。</summary>
        private static readonly MonitorSlot[] AllSlots = { MonitorSlot.Sub, MonitorSlot.Main };

        /// <summary>
        /// 枠（サブ / メイン）ごとの、保存しない状態。「消したまま」かどうか自体は、強制終了後の復旧に使うので
        /// Settings（SubTurnedOffByApp / MainTurnedOffByApp）に保存している。
        /// </summary>
        private sealed class SlotState
        {
            /// <summary>今消えている理由（None = 点灯中）。</summary>
            public SubOffKind OffKind = SubOffKind.None;

            /// <summary>点灯の命令を送っている最中か（判定ループが 0.5 秒ごとに同じ点灯を頼んでくるのを 1 回にまとめる）。</summary>
            public bool WakeInFlight;

            /// <summary>最後に消灯命令を出した時刻（UTC）。復帰時の点灯をするかどうかの判断に使う。</summary>
            public DateTime LastOffCommandUtc = DateTime.MinValue;

            /// <summary>この時刻（Environment.TickCount64）までは自動消灯しない（手動点灯後の猶予）。</summary>
            public long AutoOffSuppressedUntilTick;
        }

        private readonly Settings _settings;
        private readonly AppState _appState;
        private readonly DdcController _ddc = new();

        // 消灯・点灯の状態は UI スレッド・DDC 用スレッド・判定ループの 3 か所から触るので、このロックで守る
        private readonly object _stateGate = new();

        // MonitorSlot の値を添字にする（0 = サブ、1 = メイン）
        private readonly SlotState[] _slots = { new(), new() };

        // DDC 命令を「頼まれた順」に 1 本ずつ流すための鎖。Task.Run を個別に投げると実行順が入れ替わり、
        // 「消す → すぐ点ける」が「点ける → 消す」になってしまうことがあるため、前の命令の後ろにつなぐ
        private Task _ddcChain = Task.CompletedTask;

        private IdleMonitor? _idleMonitor;
        private HotkeyService? _hotkey;
        private SessionEndWatcher? _sessionEndWatcher;

        /// <summary>
        /// シャットダウン・サインアウトが始まったか。true の間は消灯命令を出さない
        /// （終了の直前に点灯へ戻した後で、判定ループや待ち行列の消灯が走って消えたまま残るのを防ぐ）。
        /// </summary>
        private volatile bool _sessionEnding;

        /// <summary>設定画面でキー入力を受け付けている最中か（この間は登録の取り直しをしない）。UI スレッドだけで触る。</summary>
        private bool _hotkeyCapturing;

        /// <summary>自動消灯の一時停止（トレイ、または D6 失敗）。保存しないので再起動で解除される。</summary>
        private bool _autoPaused;

        /// <summary>今の「復帰ひとまとまり」が始まった時刻と、最後に復帰コールバックが来た時刻（UTC）。</summary>
        private DateTime _resumeBurstStartUtc = DateTime.MinValue;
        private DateTime _lastResumeApplyUtc = DateTime.MinValue;

        /// <summary>復帰時の点灯失敗を通知した「復帰ひとまとまり」の開始時刻（同じ復帰で何度も通知しないため）。</summary>
        private DateTime _resumeFailureNotifiedBurstUtc = DateTime.MinValue;

        /// <summary>テスト消灯の実行中か（0 = いいえ / 1 = はい）。連打で二重に走らないようにする。</summary>
        private int _testOffRunning;

        public AppRuntime(Application app, Settings settings)
            : base(app, settings)
        {
            _settings = settings;
            _appState = new AppState(_settings)
            {
                // 設定画面の「トレイアイコンを隠す」から呼ばれる
                ApplyTrayIconVisibility = ApplyTrayIconVisibility,
                SubMonitor = this
            };
        }

        public AppState AppState => _appState;
        public Settings Settings => _settings;

        protected override Window CreateMainWindow() => new MainWindow(this);

        // ───────── 枠（サブ / メイン）の状態 ─────────

        private SlotState Slot(MonitorSlot slot) => _slots[(int)slot];

        /// <summary>その枠をこのアプリが消したままか（保存している値）。_stateGate の中で呼ぶ。</summary>
        private bool IsTurnedOff(MonitorSlot slot) =>
            slot == MonitorSlot.Main ? _settings.MainTurnedOffByApp : _settings.SubTurnedOffByApp;

        /// <summary>「消したまま」の記録を書き換える（保存は呼び出し側）。_stateGate の中で呼ぶ。</summary>
        private void SetTurnedOff(MonitorSlot slot, bool value)
        {
            if (slot == MonitorSlot.Main)
                _settings.MainTurnedOffByApp = value;
            else
                _settings.SubTurnedOffByApp = value;
        }

        /// <summary>設定の対象範囲。手で settings.json を書き換えて変な値が入っていたら「サブだけ」にする。_stateGate の中で呼ぶ。</summary>
        private MonitorTargetMode GetTargetMode() =>
            Enum.IsDefined(_settings.TargetMode) ? _settings.TargetMode : MonitorTargetMode.Sub;

        /// <summary>今の設定で判定・消灯する枠。_stateGate の中で呼ぶ。</summary>
        private MonitorSlot[] GetActiveSlots() => GetTargetMode() switch
        {
            MonitorTargetMode.Main => new[] { MonitorSlot.Main },
            MonitorTargetMode.Both => new[] { MonitorSlot.Sub, MonitorSlot.Main },
            _ => new[] { MonitorSlot.Sub }
        };

        /// <summary>
        /// 枠の送り先。サブは「サブだけ」のとき設定の対象モニター、「両方」のときは自動（メイン以外の先頭）。
        /// _stateGate の中で呼ぶ。
        /// </summary>
        private MonitorTarget GetTarget(MonitorSlot slot)
        {
            if (slot == MonitorSlot.Main)
                return new MonitorTarget(MonitorSlot.Main, null);

            string? path = GetTargetMode() == MonitorTargetMode.Sub ? _settings.TargetMonitorDevicePath : null;
            return new MonitorTarget(MonitorSlot.Sub, path);
        }

        // ───────── 起動・復帰 ─────────

        protected override void OnStartCore()
        {
            // 起動直後も「復帰」と同じ経路（OnResumeApplyCore）を通す。
            // 前回が強制終了でサブ・メインが消えたまま（〜TurnedOffByApp = true）なら、ここで点灯に戻る
            ResumeCoordinator?.BeginStartupPeriod();

            StartHotkey();
            StartSessionEndWatcher();

            // 判定ループのコールバックはバックグラウンドスレッドから来るので、UI スレッドに積んでから処理する
            _idleMonitor = new IdleMonitor(
                GetIdleContext,
                slot => UiDispatcher.TryEnqueue(() => OnAutoOffRequested(slot)),
                (slot, reason) => UiDispatcher.TryEnqueue(() => OnWakeRequested(slot, reason)));
        }

        /// <summary>
        /// ウォッチドッグ（30 秒ごと）では何もしない。
        /// false のままだとウォッチドッグが OnResumeApplyCore を呼び、ユーザーが消したサブを 30 秒ごとに点け直してしまう。
        /// </summary>
        protected override bool UseResumeWatchdog => true;

        protected override void OnResumeWatchdogCore()
        {
            // 点灯の再適用はしない。ホットキーが取れていなければ取り直すだけ（30 秒ごと・UI スレッド）
            RetryHotkeyRegistration();
        }

        /// <summary>
        /// スリープ復帰・画面復帰・ロック解除・起動直後に呼ばれる（即時 + 800〜90000 ms の遅延で何度も来る）。
        /// アプリが消灯したままの枠があれば点灯に戻す。
        /// </summary>
        protected override void OnResumeApplyCore()
        {
            // 復帰したら「使っていない時間」は最初から数え直す（スリープ中の時間を数えて、復帰直後に消さないため）
            _idleMonitor?.ResetIdleCount();

            // ログオン直後は他の常駐アプリとホットキーの取り合いになりやすいので、復帰のたびにも取り直しを試す
            RetryHotkeyRegistration();

            DateTime now = DateTime.UtcNow;
            var toWake = new List<MonitorSlot>();
            lock (_stateGate)
            {
                // 間隔が空いたら新しい復帰とみなし、ひとまとまりの開始時刻を更新する
                if (now - _lastResumeApplyUtc > TimeSpan.FromSeconds(AppConstants.ResumeBurstGapSeconds))
                    _resumeBurstStartUtc = now;
                _lastResumeApplyUtc = now;

                foreach (MonitorSlot slot in AllSlots)
                {
                    if (!IsTurnedOff(slot))
                        continue;

                    DateTime lastOff = Slot(slot).LastOffCommandUtc;

                    // 復帰したあとにユーザーが改めて消した → その意思を優先し、遅延再適用で点け直さない
                    if (lastOff >= _resumeBurstStartUtc)
                        continue;

                    // 消灯の直後に始まった「復帰」は、消灯で起きた画面構成の変更通知の可能性が高いので無視する
                    if (_resumeBurstStartUtc - lastOff < TimeSpan.FromSeconds(AppConstants.ResumeIgnoreAfterOffSeconds))
                        continue;

                    toWake.Add(slot);
                }
            }

            // サブ未接続（ノート PC を外で使っているなど）は復帰のたびに通知すると煩わしいので黙る
            foreach (MonitorSlot slot in toWake)
                _ = TurnOnCoreAsync("resume", slot, notifyIfNotFound: false, isManual: false);
        }

        // ───────── シャットダウン・サインアウト ─────────

        private void StartSessionEndWatcher()
        {
            try
            {
                _sessionEndWatcher = new SessionEndWatcher();
                _sessionEndWatcher.SessionEnding += OnSessionEnding;
                _sessionEndWatcher.SessionEndCancelled += OnSessionEndCancelled;
            }
            catch (Exception ex)
            {
                // 作れなくても常駐の機能は動くので、記録だけして続ける
                AppendLifetimeLog($"session-end-window-failed {ex.Message}");
            }
        }

        /// <summary>
        /// シャットダウン・再起動・サインアウトの直前（UI スレッド・同期）。
        /// Windows は終了時にこのアプリの終了処理（OnExitCore）を通さずプロセスを止めるので、ここで点灯に戻す。
        /// 戻さないとモニター本体がスタンバイ（D6=4）のまま残り、次に PC を起動してもアプリが起動して
        /// 点灯の命令を送るまで消えたままになる。
        /// </summary>
        private void OnSessionEnding()
        {
            _sessionEnding = true;
            AppendLifetimeLog("session-ending");
            RestoreAllSync("session-end");
        }

        /// <summary>終了が取り消された。消灯の禁止を解いて、止めていた間の時間で即消灯しないよう数え直す。</summary>
        private void OnSessionEndCancelled()
        {
            _sessionEnding = false;
            _idleMonitor?.ResetIdleCount();
            AppendLifetimeLog("session-end-cancelled");
        }

        // ───────── 自動判定（IdleMonitor からの依頼。UI スレッド） ─────────

        /// <summary>判定ループに渡す今の状態（バックグラウンドスレッドから呼ばれる）。</summary>
        private IdleContext GetIdleContext()
        {
            lock (_stateGate)
            {
                var slots = new List<SlotContext>(2);
                foreach (MonitorSlot slot in GetActiveSlots())
                {
                    SlotState state = Slot(slot);

                    // 強制終了後の起動直後など、理由が分からないまま消えている場合は「手動」扱い（ウィンドウ出現で点けない）
                    SubOffKind kind = !IsTurnedOff(slot) ? SubOffKind.None
                        : state.OffKind == SubOffKind.None ? SubOffKind.Manual
                        : state.OffKind;

                    slots.Add(new SlotContext(slot, GetTarget(slot), kind, state.AutoOffSuppressedUntilTick));
                }

                return new IdleContext(slots, _autoPaused, _settings.AutoOffSeconds);
            }
        }

        private void OnAutoOffRequested(MonitorSlot slot)
        {
            lock (_stateGate)
            {
                // 判定から実行までの間に状況が変わっていたら（手動で消した・一時停止した・対象から外した）やめる
                if (IsTurnedOff(slot) || _autoPaused || !GetActiveSlots().Contains(slot))
                    return;
            }

            AppendLifetimeLog($"auto-off slot={slot}");
            _ = TurnOffCoreAsync("auto", slot, SubOffKind.Auto);
        }

        private void OnWakeRequested(MonitorSlot slot, WakeReason reason)
        {
            lock (_stateGate)
            {
                SlotState state = Slot(slot);
                if (!IsTurnedOff(slot) || state.WakeInFlight)
                    return;
                state.WakeInFlight = true;
            }

            AppendLifetimeLog($"wake slot={slot} reason={reason}");
            _ = WakeAsync();

            async Task WakeAsync()
            {
                try
                {
                    DdcResult result = await TurnOnCoreAsync(reason.ToString(), slot, notifyIfNotFound: true, isManual: true);
                    if (result != DdcResult.Success)
                    {
                        // 点けられなかったときに、ウィンドウがある限り 0.5 秒ごとに再送し続けないよう「手動で消した」扱いに変える
                        lock (_stateGate)
                        {
                            if (IsTurnedOff(slot))
                                Slot(slot).OffKind = SubOffKind.Manual;
                        }
                    }
                }
                finally
                {
                    lock (_stateGate)
                        Slot(slot).WakeInFlight = false;
                }
            }
        }

        // ───────── ホットキー ─────────

        private void StartHotkey()
        {
            try
            {
                _hotkey = new HotkeyService();
                _hotkey.Pressed += OnHotkeyPressed;
            }
            catch (Exception ex)
            {
                AppendLifetimeLog($"hotkey-window-failed {ex.Message}");
                return;
            }

            // 「なし」に設定してある（キー 0）なら登録しない。窓は作っておくので、後から設定画面で付け直せる
            if (_settings.HotkeyVirtualKey == 0)
                return;

            if (_hotkey.TryRegister(_settings.HotkeyModifiers, _settings.HotkeyVirtualKey))
                return;

            // 他のアプリが同じ組み合わせを使っていると登録できない。トレイが出てから知らせる
            string keys = HotkeyService.Format(_settings.HotkeyModifiers, _settings.HotkeyVirtualKey);
            AppendLifetimeLog($"hotkey-register-failed {keys}");
            _ = Task.Run(async () =>
            {
                await Task.Delay(StartupHotkeyFailureNoticeDelayMs).ConfigureAwait(false);
                ShowTrayBalloon(
                    Strings.Get("Tray_HotkeyFailedTitle"),
                    Strings.Format("Tray_HotkeyFailedBody", keys),
                    isWarning: true);
            });
        }

        /// <summary>
        /// ホットキーが登録できていなければ登録し直す（UI スレッド）。
        /// 起動時に他のアプリが同じキーを一時的に持っていても、手放された後で効くようにするため。
        /// 「なし」設定・設定画面で入力中・すでに登録済みなら何もしない。
        /// </summary>
        private void RetryHotkeyRegistration()
        {
            if (_hotkey == null || _hotkey.IsRegistered || _hotkeyCapturing || _settings.HotkeyVirtualKey == 0)
                return;

            if (_hotkey.TryRegister(_settings.HotkeyModifiers, _settings.HotkeyVirtualKey))
                AppendLifetimeLog($"hotkey-registered-retry {HotkeyService.Format(_settings.HotkeyModifiers, _settings.HotkeyVirtualKey)}");
        }

        /// <summary>
        /// ホットキー: 押すたびに切り替える（どれか 1 つでも消灯中なら全部点灯、全部点灯中なら対象を全部消灯）。
        /// UI スレッドで呼ばれる。
        /// </summary>
        private void OnHotkeyPressed()
        {
            bool anyOff;
            lock (_stateGate)
                anyOff = AllSlots.Any(IsTurnedOff);

            if (anyOff)
                _ = TurnSubOnAsync();
            else
                _ = TurnSubOffAsync();
        }

        // ───────── 消灯・点灯（トレイ・ホットキー・設定画面から呼ぶ。UI スレッド） ─────────

        /// <summary>対象（サブ / メイン / 両方）を今すぐ消灯する（手動）。</summary>
        public Task<DdcResult> TurnSubOffAsync()
        {
            MonitorSlot[] slots;
            lock (_stateGate)
                slots = GetActiveSlots();

            return CombineAsync(slots.Select(slot => TurnOffCoreAsync("manual", slot, SubOffKind.Manual)));
        }

        /// <summary>
        /// 今すぐ点灯する（手動。点灯後しばらくは自動消灯しない）。
        /// 今の対象に加えて、対象から外れたが消したままの枠も点ける（消えたまま残さないため）。
        /// </summary>
        public Task<DdcResult> TurnSubOnAsync()
        {
            MonitorSlot[] slots;
            lock (_stateGate)
                slots = GetActiveSlots().Union(AllSlots.Where(IsTurnedOff)).ToArray();

            return CombineAsync(slots.Select(slot => TurnOnCoreAsync("manual", slot, notifyIfNotFound: true, isManual: true)));
        }

        /// <summary>
        /// テスト消灯: 対象を消灯して <see cref="AppConstants.TestOffSeconds"/> 秒後に自動で点灯する（DDC が効くかの確認用）。
        /// 実行中にもう一度呼ばれても何もしない。
        /// </summary>
        public async Task RunTestOffAsync()
        {
            if (Interlocked.Exchange(ref _testOffRunning, 1) != 0)
                return;

            try
            {
                MonitorSlot[] slots;
                lock (_stateGate)
                    slots = GetActiveSlots();

                AppendLifetimeLog("test-off start");
                DdcResult[] off = await Task.WhenAll(slots.Select(slot => TurnOffCoreAsync("test", slot, SubOffKind.Manual)));

                // 消せた枠だけ後で点ける（消せなかった枠は触らない）
                MonitorSlot[] turnedOff = slots.Where((_, i) => off[i] == DdcResult.Success).ToArray();
                if (turnedOff.Length == 0)
                    return;

                await Task.Delay(TimeSpan.FromSeconds(AppConstants.TestOffSeconds));

                // 待っている間に終了した場合は、終了処理（OnExitCore）が点灯に戻すのでここでは触らない
                if (IsExitingProcess)
                    return;

                DdcResult on = await CombineAsync(turnedOff.Select(slot => TurnOnCoreAsync("test", slot, notifyIfNotFound: true, isManual: true)));
                AppendLifetimeLog($"test-off done on={on}");
            }
            finally
            {
                Interlocked.Exchange(ref _testOffRunning, 0);
            }
        }

        public bool IsTestOffRunning => Volatile.Read(ref _testOffRunning) != 0;

        /// <summary>複数の命令の結果を 1 つにまとめる（全部成功なら Success、そうでなければ最初の失敗）。</summary>
        private static async Task<DdcResult> CombineAsync(IEnumerable<Task<DdcResult>> tasks)
        {
            DdcResult[] results = await Task.WhenAll(tasks);
            return results.FirstOrDefault(r => r != DdcResult.Success, DdcResult.Success);
        }

        private Task<DdcResult> TurnOffCoreAsync(string reason, MonitorSlot slot, SubOffKind kind)
        {
            // シャットダウン中は消さない（終了直前に点灯へ戻した後で消えると、次の起動まで消えたまま残るため）
            if (_sessionEnding)
                return Task.FromResult(DdcResult.Cancelled);

            uint offValue = GetPowerOffValue();
            MonitorTarget target;
            lock (_stateGate)
            {
                // 命令を出す「前」に記録して保存する。送信中に強制終了されても、次回起動時に点灯へ戻せるようにするため
                SlotState state = Slot(slot);
                state.LastOffCommandUtc = DateTime.UtcNow;
                state.OffKind = kind;
                SetTurnedOff(slot, true);
                target = GetTarget(slot);
            }
            SaveSettingsOnUiThread();
            _idleMonitor?.ResetIdleCount(slot);

            return EnqueueDdc(() =>
            {
                DdcResult result = _ddc.SetPowerMode(offValue, verify: false, target);
                // Cancelled（終了処理中で送らなかった）は取り消さない。前の消灯で既に消えていることがあり、
                // 記録を消すと終了時の点灯から漏れて消えたまま残るため（記録が残っていても点灯を送るだけで害はない）
                if (result is DdcResult.MonitorNotFound or DdcResult.NoPhysicalMonitor)
                {
                    // 命令そのものを送れていない＝消えていないので、「消したまま」の記録を取り消す
                    lock (_stateGate)
                    {
                        SetTurnedOff(slot, false);
                        Slot(slot).OffKind = SubOffKind.None;
                    }
                    SaveSettingsOnUiThread();
                }

                if (result is not (DdcResult.Success or DdcResult.Cancelled))
                    ReportFailure(isOff: true, result, reason, slot);

                return result;
            });
        }

        /// <param name="isManual">
        /// true なら手動点灯（トレイ・ホットキー・カーソル進入・ウィンドウ出現・テスト）。
        /// 点灯後 <see cref="AppConstants.ManualOnGraceSeconds"/> 秒は自動消灯しない。
        /// </param>
        /// <param name="targetOverride">対象を変えるときに旧対象へ送る場合だけ指定する。</param>
        private Task<DdcResult> TurnOnCoreAsync(string reason, MonitorSlot slot, bool notifyIfNotFound, bool isManual, MonitorTarget? targetOverride = null)
        {
            MonitorTarget target;
            lock (_stateGate)
            {
                // 猶予は「頼んだ時点」から数える（DDC の応答待ちの間に判定ループが消してしまわないように）
                if (isManual)
                    Slot(slot).AutoOffSuppressedUntilTick = Environment.TickCount64 + AppConstants.ManualOnGraceSeconds * 1000L;
                target = targetOverride ?? GetTarget(slot);
            }

            return EnqueueDdc(() =>
            {
                // 点灯は読み戻して確認する（点いたつもりで消えたまま、が一番困るため）
                DdcResult result = _ddc.SetPowerMode(AppConstants.PowerModeOn, verify: true, target);
                if (result == DdcResult.Success)
                {
                    lock (_stateGate)
                    {
                        SetTurnedOff(slot, false);
                        Slot(slot).OffKind = SubOffKind.None;
                    }
                    SaveSettingsOnUiThread();
                    _idleMonitor?.ResetIdleCount(slot);
                    return result;
                }

                if (result != DdcResult.Cancelled && (result != DdcResult.MonitorNotFound || notifyIfNotFound))
                    ReportFailure(isOff: false, result, reason, slot);

                return result;
            });
        }

        /// <summary>DDC 命令を前の命令の後ろにつないで、バックグラウンドスレッドで実行する。</summary>
        private Task<DdcResult> EnqueueDdc(Func<DdcResult> work)
        {
            lock (_stateGate)
            {
                // 終了処理・シャットダウンが始まっていたら送らない
                // （終了時の点灯より後に、待ち行列の消灯が走って消えたまま残るのを防ぐ）
                Task<DdcResult> next = _ddcChain.ContinueWith(
                    _ => IsExitingProcess || _sessionEnding ? DdcResult.Cancelled : work(),
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default);

                // ContinueWith（None）は前の命令が例外で終わっても実行されるので、1 回の失敗で鎖が止まらない
                _ddcChain = next;
                return next;
            }
        }

        /// <summary>設定の消灯値（4 か 5）。手で settings.json を書き換えて変な値が入っていたら 4 にする。</summary>
        private uint GetPowerOffValue() =>
            _settings.PowerOffValue is AppConstants.PowerModeStandby or AppConstants.PowerModeOff
                ? _settings.PowerOffValue
                : AppConstants.DefaultPowerOffValue;

        // ───────── 設定画面からの操作（ISubMonitorControl。UI スレッド） ─────────

        public IReadOnlyList<MonitorInfo> GetMonitors() => MonitorEnumerator.GetMonitors();

        public IReadOnlyList<MonitorTarget> GetActiveTargets()
        {
            lock (_stateGate)
                return GetActiveSlots().Select(GetTarget).ToArray();
        }

        public void SetTargetMonitor(MonitorTargetMode mode, string? devicePath)
        {
            if (!Enum.IsDefined(mode))
                return;

            // 消したままの枠と、その「変える前の」送り先を控えておく
            var offTargets = new List<(MonitorSlot Slot, MonitorTarget Target)>();
            lock (_stateGate)
            {
                // 「サブだけ」以外では対象モニターの指定は使わないので、今の値を残す（戻したときに元の指定に戻る）
                string? newPath = mode == MonitorTargetMode.Sub ? devicePath : _settings.TargetMonitorDevicePath;
                if (GetTargetMode() == mode
                    && string.Equals(_settings.TargetMonitorDevicePath, newPath, StringComparison.OrdinalIgnoreCase))
                    return;

                foreach (MonitorSlot slot in AllSlots)
                {
                    if (IsTurnedOff(slot))
                        offTargets.Add((slot, GetTarget(slot)));
                }

                _settings.TargetMode = mode;
                _settings.TargetMonitorDevicePath = newPath;
            }
            SaveSettingsOnUiThread();
            _idleMonitor?.ResetIdleCount();

            // 消灯中に対象を変えたら、旧対象を点灯に戻す（新しい対象からは旧対象を操作できなくなり、消えたまま残るため）
            foreach ((MonitorSlot slot, MonitorTarget oldTarget) in offTargets)
                _ = TurnOnCoreAsync("retarget", slot, notifyIfNotFound: true, isManual: true, targetOverride: oldTarget);
        }

        public void SetAutoOffSeconds(int seconds)
        {
            // 負の値は「Windows の設定に従う」にそろえる
            if (seconds < 0)
                seconds = AppConstants.AutoOffFollowWindows;

            lock (_stateGate)
            {
                if (_settings.AutoOffSeconds == seconds)
                    return;
                _settings.AutoOffSeconds = seconds;
            }
            _settings.Save();

            // 変える前の待ち時間で数えていた分で、すぐ消えないよう数え直す
            _idleMonitor?.ResetIdleCount();
        }

        public void SetPowerOffValue(uint value)
        {
            if (value is not (AppConstants.PowerModeStandby or AppConstants.PowerModeOff))
                return;

            _settings.PowerOffValue = value;
            _settings.Save();
        }

        public PowerTimeout GetCurrentTimeout() => PowerTimeoutReader.Read();

        public bool IsHotkeyRegistered => _hotkey?.IsRegistered == true;

        public void BeginHotkeyCapture()
        {
            _hotkeyCapturing = true;
            _hotkey?.Unregister();
        }

        public bool ApplyHotkey(uint modifiers, uint virtualKey)
        {
            _hotkeyCapturing = false;
            if (_hotkey == null)
                return false;

            if (!_hotkey.TryRegister(modifiers, virtualKey))
            {
                // 他のアプリが使っている組み合わせなど。今までのキーに戻しておく
                _hotkey.TryRegister(_settings.HotkeyModifiers, _settings.HotkeyVirtualKey);
                return false;
            }

            _settings.HotkeyModifiers = modifiers;
            _settings.HotkeyVirtualKey = virtualKey;
            _settings.Save();
            return true;
        }

        public void CancelHotkeyCapture()
        {
            _hotkeyCapturing = false;
            _hotkey?.TryRegister(_settings.HotkeyModifiers, _settings.HotkeyVirtualKey);
        }

        public void ClearHotkey()
        {
            _hotkeyCapturing = false;
            // 修飾キー・キーとも 0 を「なし」として保存する（TryRegister は 0 を登録しないので、取消時も外れたまま）
            _hotkey?.Unregister();
            _settings.HotkeyModifiers = 0;
            _settings.HotkeyVirtualKey = 0;
            _settings.Save();
        }

        // ───────── 通知 ─────────

        private void ReportFailure(bool isOff, DdcResult result, string reason, MonitorSlot slot)
        {
            AppendLifetimeLog($"ddc-{(isOff ? "off" : "on")}-failed slot={slot} reason={reason} result={result}");

            // D6 が通らない（応答なし・確認できない）なら、勝手に消し続けないよう自動消灯を止める。
            // モニター未接続（MonitorNotFound）は D6 の問題ではないので止めない
            bool pausedNow = false;
            if (result is DdcResult.SetFailed or DdcResult.NoPhysicalMonitor or DdcResult.VerifyFailed)
            {
                lock (_stateGate)
                {
                    pausedNow = !_autoPaused;
                    _autoPaused = true;
                }
            }

            if (reason == "resume")
            {
                // 復帰時は同じ復帰の中で何度も再試行するので、通知はその復帰で 1 回だけにする
                lock (_stateGate)
                {
                    if (_resumeFailureNotifiedBurstUtc == _resumeBurstStartUtc && !pausedNow)
                        return;
                    _resumeFailureNotifiedBurstUtc = _resumeBurstStartUtc;
                }
            }

            string title = Strings.Get(isOff ? "Tray_DdcOffFailedTitle" : "Tray_DdcOnFailedTitle");
            string body = Strings.Get(result switch
            {
                // メインが見つからないことは普通ないが、念のためサブと文言を分ける
                DdcResult.MonitorNotFound => slot == MonitorSlot.Main ? "Ddc_MainMonitorNotFound" : "Ddc_MonitorNotFound",
                DdcResult.NoPhysicalMonitor => "Ddc_NoPhysicalMonitor",
                DdcResult.VerifyFailed => "Ddc_VerifyFailed",
                _ => "Ddc_SetFailed"
            });
            if (pausedNow)
                body += "\n" + Strings.Get("Ddc_AutoPaused");

            // トレイは UI スレッドの持ち物。ShowTrayBalloon が UI スレッドに積んで出すので、ここから呼んでよい
            ShowTrayBalloon(title, body, isWarning: true);
        }

        private void SaveSettingsOnUiThread()
        {
            // 設定画面（UI スレッド）の保存と同時に書いてファイルを取り合わないよう、保存は UI スレッドに集める
            if (UiDispatcher.HasThreadAccess)
                _settings.Save();
            else
                UiDispatcher.TryEnqueue(_settings.Save);
        }

        // ───────── トレイ ─────────

        protected override IReadOnlyList<TrayMenuItem>? GetTrayMenuItems()
        {
            bool paused;
            lock (_stateGate)
                paused = _autoPaused;

            // 右クリックのたびに呼ばれるので、「一時停止」のチェックは今の状態で付ける
            return
            [
                new TrayMenuItem(Strings.Get("Tray_TurnOffNow"), () => _ = TurnSubOffAsync()),
                new TrayMenuItem(Strings.Get("Tray_TurnOnNow"), () => _ = TurnSubOnAsync()),
                new TrayMenuItem(Strings.Get("Tray_Pause"), TogglePause, IsChecked: paused)
            ];
        }

        /// <summary>トレイの「一時停止」: 自動消灯の ON / OFF を切り替える（点灯の判定は止めない）。</summary>
        private void TogglePause()
        {
            bool paused;
            lock (_stateGate)
            {
                _autoPaused = !_autoPaused;
                paused = _autoPaused;
            }

            // 再開したら、止めていた間の時間で即消灯しないよう最初から数え直す
            _idleMonitor?.ResetIdleCount();
            AppendLifetimeLog($"auto-paused={paused}");
        }

        // ───────── 終了・クラッシュ時の復旧 ─────────

        protected override void OnExitCore()
        {
            // 判定ループとホットキーを先に止める（終了処理の途中で自動消灯が走らないように）
            _idleMonitor?.Dispose();
            _idleMonitor = null;
            _hotkey?.Dispose();
            _hotkey = null;
            _sessionEndWatcher?.Dispose();
            _sessionEndWatcher = null;

            // 終了時は必ず点灯に戻す（消えたまま常駐が居なくなると、手で電源ボタンを押すしかなくなるため）
            RestoreAllSync("exit");
        }

        /// <summary>
        /// 未処理例外の発生時に呼ぶ（App から。任意のスレッド）。消灯したままなら点灯へ戻す。
        /// ここ自体が例外を投げると元の例外処理を邪魔するので、すべて握りつぶす。
        /// </summary>
        public void RestoreSubMonitorAfterCrash(string reason)
        {
            try
            {
                RestoreAllSync(reason);
            }
            catch
            {
            }
        }

        /// <summary>
        /// 消灯したままの枠（サブ・メイン）を、その場で（同期的に）点灯へ戻す。
        /// 終了・シャットダウン・クラッシュの経路では非同期を待てないため。
        /// </summary>
        private void RestoreAllSync(string reason)
        {
            var targets = new List<(MonitorSlot Slot, MonitorTarget Target)>();
            lock (_stateGate)
            {
                foreach (MonitorSlot slot in AllSlots)
                {
                    if (IsTurnedOff(slot))
                        targets.Add((slot, GetTarget(slot)));
                }
            }

            if (targets.Count == 0)
                return;

            bool changed = false;
            foreach ((MonitorSlot slot, MonitorTarget target) in targets)
            {
                // DdcController 内のロックで、走行中の命令が終わってから送られる（I2C の命令は混ざらない）
                DdcResult result = _ddc.SetPowerMode(AppConstants.PowerModeOn, verify: true, target);
                AppendLifetimeLog($"restore reason={reason} slot={slot} result={result}");
                if (result != DdcResult.Success)
                    continue;

                lock (_stateGate)
                {
                    SetTurnedOff(slot, false);
                    Slot(slot).OffKind = SubOffKind.None;
                }
                changed = true;
            }

            if (!changed)
                return;

            try
            {
                _settings.Save();
            }
            catch
            {
            }
        }
    }
}
