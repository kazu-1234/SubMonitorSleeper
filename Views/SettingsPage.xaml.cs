using System;
using System.Collections.Generic;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using SubMonitorSleeper.Services;
using Windows.System;
using Windows.UI.Core;
using WinUiShared;

namespace SubMonitorSleeper.Views
{
    public sealed partial class SettingsPage : Page
    {
        private AppState? _state;
        private bool _isInitializing;
        private readonly ThemeComboBoxBinder _theme;
        private readonly AutostartSettingsController _autostart;

        public SettingsPage()
        {
            InitializeComponent();
            // 設定画面の ComboBox はすべて同じ見た目（右寄せ・選択中の文字に合わせた幅・同じ余白）にそろえる
            CompactComboBoxHelper.AttachFitToSelectedText(TargetMonitorComboBox);
            CompactComboBoxHelper.AttachFitToSelectedText(PowerOffValueComboBox);
            CompactComboBoxHelper.AttachFitToSelectedText(WaitTimeComboBox);
            _theme = new ThemeComboBoxBinder(
                ThemeComboBox,
                get: () => _state?.Settings.ThemePreference ?? AppThemePreference.System,
                set: value => { if (_state != null) _state.Settings.ThemePreference = value; },
                save: () => _state?.Settings.Save());

            _autostart = new AutostartSettingsController(new AutostartSettingsControls
            {
                AutoStartToggle = AutoStartToggle,
                Expander = AutoStartExpander,
                UseLogonTaskCheckBox = AutostartTaskOnlyCheckBox,
                TypeLine = AutostartTypeLine,
                PathLine = AutostartPathLine,
                RefreshButton = RefreshAutostartButton,
                HideTrayIconCheckBox = HideTrayIconCheckBox,
                ShowStartupNotificationCheckBox = ShowStartupNotificationCheckBox
            }, AppSetup.Autostart);
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _state = e.Parameter as AppState;
            if (_state == null)
                return;

            _isInitializing = true;

            _theme.Load();
            _autostart.Bind(AutostartSettingsAccess.For(_state.Settings, () => _state.ApplyTrayIconVisibility?.Invoke()));

            LoadTargetMonitorList();
            LoadPowerOffValueList();
            ShowCurrentHotkey();
            LoadWaitTimeList();
            RefreshTargetMonitorText();

            // ページを開き直したときにテスト中なら、ボタンを押せない状態に合わせる
            TestOffButton.IsEnabled = _state.SubMonitor?.IsTestOffRunning != true;

            _isInitializing = false;
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            // キー入力の受付中にページを離れたら、外していたホットキーを登録し直す
            CancelHotkeyCapture();
            base.OnNavigatedFrom(e);
        }

        // ───────── 対象モニター ─────────

        // ComboBox の各項目に対応する「範囲」と固定 ID（先頭 3 つは 自動（サブ, null）/ メインだけ / 両方）
        private readonly List<(MonitorTargetMode Mode, string? Path)> _targetMonitorItems = new();

        private void LoadTargetMonitorList()
        {
            if (_state?.SubMonitor == null)
                return;

            TargetMonitorComboBox.Items.Clear();
            _targetMonitorItems.Clear();

            TargetMonitorComboBox.Items.Add(Strings.Get("Settings_TargetMonitor_Auto"));
            _targetMonitorItems.Add((MonitorTargetMode.Sub, null));
            TargetMonitorComboBox.Items.Add(Strings.Get("Settings_TargetMonitor_MainOnly"));
            _targetMonitorItems.Add((MonitorTargetMode.Main, null));
            TargetMonitorComboBox.Items.Add(Strings.Get("Settings_TargetMonitor_Both"));
            _targetMonitorItems.Add((MonitorTargetMode.Both, null));

            foreach (MonitorInfo monitor in _state.SubMonitor.GetMonitors())
            {
                // 製品名が取れないモニターは DISPLAYn だけを出す。メインには印を付けて、誤ってメインを消さないようにする
                string name = string.IsNullOrEmpty(monitor.FriendlyName)
                    ? monitor.ShortDeviceName
                    : Strings.Format("Settings_TargetMonitor_ItemFormat", monitor.FriendlyName, monitor.ShortDeviceName);
                if (monitor.IsPrimary)
                    name += Strings.Get("Settings_TargetMonitor_PrimarySuffix");

                TargetMonitorComboBox.Items.Add(name);
                _targetMonitorItems.Add((MonitorTargetMode.Sub, monitor.DevicePath));
            }

            MonitorTargetMode mode = _state.Settings.TargetMode;
            string? saved = _state.Settings.TargetMonitorDevicePath;
            int index = mode switch
            {
                MonitorTargetMode.Main => _targetMonitorItems.FindIndex(i => i.Mode == MonitorTargetMode.Main),
                MonitorTargetMode.Both => _targetMonitorItems.FindIndex(i => i.Mode == MonitorTargetMode.Both),
                _ => _targetMonitorItems.FindIndex(i =>
                    i.Mode == MonitorTargetMode.Sub && string.Equals(i.Path, saved, StringComparison.OrdinalIgnoreCase))
            };
            if (index < 0)
            {
                // 保存してあるモニターが今つながっていない。勝手に選び直さず、「未接続」として選んだままにする
                TargetMonitorComboBox.Items.Add(Strings.Get("Settings_TargetMonitor_Disconnected"));
                _targetMonitorItems.Add((MonitorTargetMode.Sub, saved));
                index = _targetMonitorItems.Count - 1;
            }

            TargetMonitorComboBox.SelectedIndex = index;
        }

        private void TargetMonitorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing || _state?.SubMonitor == null)
                return;

            int index = TargetMonitorComboBox.SelectedIndex;
            if (index < 0 || index >= _targetMonitorItems.Count)
                return;

            (MonitorTargetMode mode, string? path) = _targetMonitorItems[index];
            _state.SubMonitor.SetTargetMonitor(mode, path);
            RefreshTargetMonitorText();
        }

        /// <summary>
        /// テスト消灯カードの説明欄に、今の対象（「自動」なら実際に選ばれる 1 枚、「両方」なら 2 枚）を出す。
        /// 見つからないモニターは「見つかりません」と出す。
        /// </summary>
        private void RefreshTargetMonitorText()
        {
            if (_state?.SubMonitor == null)
                return;

            var parts = new List<string>();
            foreach (MonitorTarget target in _state.SubMonitor.GetActiveTargets())
            {
                MonitorInfo? monitor = target.Resolve();
                parts.Add(monitor == null
                    ? Strings.Get(target.Slot == MonitorSlot.Main ? "Settings_TargetMonitor_MainNotFound" : "Settings_TargetMonitor_SubNotFound")
                    : Strings.Format(
                        "Settings_TargetMonitor_SizeFormat",
                        monitor.ShortDeviceName,
                        monitor.Bounds.Width,
                        monitor.Bounds.Height));
            }

            TargetMonitorText.Text = Strings.Format(
                "Settings_TargetMonitor_ListFormat",
                string.Join(Strings.Get("Settings_TargetMonitor_Separator"), parts));
        }

        // ───────── 消灯時の D6 値 ─────────

        // ComboBox の並び（0 = 4 スタンバイ、1 = 5 電源オフ）と D6 の値の対応
        private static readonly uint[] PowerOffValues = { AppConstants.PowerModeStandby, AppConstants.PowerModeOff };

        private void LoadPowerOffValueList()
        {
            if (_state == null)
                return;

            PowerOffValueComboBox.Items.Clear();
            PowerOffValueComboBox.Items.Add(Strings.Get("Settings_PowerOffValue_Standby"));
            PowerOffValueComboBox.Items.Add(Strings.Get("Settings_PowerOffValue_Off"));

            int index = Array.IndexOf(PowerOffValues, _state.Settings.PowerOffValue);
            PowerOffValueComboBox.SelectedIndex = index < 0 ? 0 : index;
        }

        private void PowerOffValueComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing || _state?.SubMonitor == null)
                return;

            int index = PowerOffValueComboBox.SelectedIndex;
            if (index >= 0 && index < PowerOffValues.Length)
                _state.SubMonitor.SetPowerOffValue(PowerOffValues[index]);
        }

        // ───────── ホットキー ─────────

        /// <summary>キー入力の受付中か。</summary>
        private bool _isCapturingHotkey;

        /// <summary>
        /// 受付を終えたキーの「離した」イベントを捨てるか。Space / Enter はボタンを離したときに Click が起きるので、
        /// これを捨てないと確定した直後にまた受付が始まってしまう。
        /// </summary>
        private bool _swallowNextKeyUp;

        private void ShowCurrentHotkey()
        {
            if (_state == null)
                return;

            // キー 0 は「なし」（ホットキーを使わない）
            bool isNone = _state.Settings.HotkeyVirtualKey == 0;
            HotkeyButton.Content = isNone
                ? Strings.Get("Settings_Hotkey_None")
                : HotkeyService.Format(_state.Settings.HotkeyModifiers, _state.Settings.HotkeyVirtualKey);

            // 設定上はキーがあるのに登録できていない（他のアプリが先に使っている）なら、押しても効かないことを出しておく。
            // 表示だけ Ctrl+Alt+M のままだと、効かない理由が分からないため
            bool notWorking = !isNone && _state.SubMonitor?.IsHotkeyRegistered == false;
            SetHotkeyStatus(notWorking ? Strings.Get("Settings_Hotkey_NotRegistered") : string.Empty);
        }

        /// <summary>
        /// ホットキー行の説明欄に文言を出す。空なら欄ごと畳む
        /// （空の TextBlock が残ると見出しが上に寄り、他の行と縦位置がずれるため）。
        /// </summary>
        private void SetHotkeyStatus(string text)
        {
            HotkeyStatusText.Text = text;
            HotkeyStatusText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void HotkeyButton_Click(object sender, RoutedEventArgs e)
        {
            if (_state?.SubMonitor == null || _isCapturingHotkey)
                return;

            // 受付の間は今のホットキーを外す（押したときにサブの切り替えが動かないように）
            _isCapturingHotkey = true;
            _state.SubMonitor.BeginHotkeyCapture();
            HotkeyButton.Content = Strings.Get("Settings_Hotkey_Capturing");
            // 受付中は操作の案内（Esc で取消 / Delete・Backspace で「なし」）を出す
            SetHotkeyStatus(Strings.Get("Settings_Hotkey_CaptureHint"));
        }

        private void HotkeyButton_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (!_isCapturingHotkey || _state?.SubMonitor == null)
                return;

            // 受付中のキーはボタン操作や Alt のメニュー移動に使わせない
            e.Handled = true;

            if (e.Key == VirtualKey.Escape)
            {
                _swallowNextKeyUp = true;
                CancelHotkeyCapture();
                return;
            }

            // 修飾キーだけを押した段階では、まだ確定しない（次の通常キーを待つ）
            if (IsModifierKey(e.Key))
                return;

            uint modifiers = ReadCurrentModifiers();

            // 修飾キー無しの Delete / Backspace は「なし」にする操作（ホットキーを使わない）
            if (modifiers == 0 && e.Key is VirtualKey.Delete or VirtualKey.Back)
            {
                _swallowNextKeyUp = true;
                _isCapturingHotkey = false;
                _state.SubMonitor.ClearHotkey();
                ShowCurrentHotkey();
                return;
            }

            if (modifiers == 0)
            {
                // 修飾キー無しの 1 文字はふだんの入力とぶつかるので受け付けない
                SetHotkeyStatus(Strings.Get("Settings_Hotkey_NeedModifier"));
                return;
            }

            _swallowNextKeyUp = true;
            _isCapturingHotkey = false;
            bool ok = _state.SubMonitor.ApplyHotkey(modifiers, (uint)e.Key);
            ShowCurrentHotkey();
            // 新しいキーが取れなかったときは、今の状態表示より「その組み合わせは使えない」を優先して出す
            if (!ok)
                SetHotkeyStatus(Strings.Get("Settings_Hotkey_RegisterFailed"));
        }

        private void HotkeyButton_PreviewKeyUp(object sender, KeyRoutedEventArgs e)
        {
            if (_swallowNextKeyUp)
            {
                _swallowNextKeyUp = false;
                e.Handled = true;
            }
        }

        private void HotkeyButton_LostFocus(object sender, RoutedEventArgs e) => CancelHotkeyCapture();

        /// <summary>受付を取り消して、元のホットキーを登録し直す（受付中でなければ何もしない）。</summary>
        private void CancelHotkeyCapture()
        {
            if (!_isCapturingHotkey)
                return;

            _isCapturingHotkey = false;
            _state?.SubMonitor?.CancelHotkeyCapture();
            ShowCurrentHotkey();
        }

        private static bool IsModifierKey(VirtualKey key) => key is
            VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl or
            VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu or
            VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift or
            VirtualKey.LeftWindows or VirtualKey.RightWindows;

        /// <summary>今押されている修飾キーを RegisterHotKey の形（MOD_CONTROL など）で返す。</summary>
        private static uint ReadCurrentModifiers()
        {
            uint modifiers = 0;
            if (IsDown(VirtualKey.Control)) modifiers |= AppConstants.ModControl;
            if (IsDown(VirtualKey.Menu)) modifiers |= AppConstants.ModAlt;
            if (IsDown(VirtualKey.Shift)) modifiers |= AppConstants.ModShift;
            if (IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows)) modifiers |= AppConstants.ModWin;
            return modifiers;

            static bool IsDown(VirtualKey key) =>
                InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
        }

        // ───────── 待ち時間 ─────────

        // ComboBox の各項目に対応する秒数（-1 = Windows の設定に従う、0 = なし）
        private readonly List<int> _waitTimeValues = new();

        /// <summary>
        /// 待ち時間の一覧を作る。先頭は「Windows の設定に従う（今の値）」で、今まで通りの動き。
        /// 続いて AppConstants.AutoOffPresetSeconds の時間、末尾に「なし（自動消灯しない）」。
        /// </summary>
        private void LoadWaitTimeList()
        {
            if (_state?.SubMonitor == null)
                return;

            WaitTimeComboBox.Items.Clear();
            _waitTimeValues.Clear();

            // 先頭: Windows の「画面をオフにする」時間の今の値も添えて、選ぶと何分になるか分かるようにする
            PowerTimeout timeout = _state.SubMonitor.GetCurrentTimeout();
            string follow = timeout.Seconds == 0
                ? Strings.Get("Settings_WaitTime_FollowNone")
                : Strings.Format(timeout.IsAcPower ? "Settings_WaitTime_FollowAc" : "Settings_WaitTime_FollowDc", FormatDuration(timeout.Seconds));
            AddWaitTimeItem(follow, AppConstants.AutoOffFollowWindows);

            foreach (int seconds in AppConstants.AutoOffPresetSeconds)
                AddWaitTimeItem(FormatDuration((uint)seconds), seconds);

            AddWaitTimeItem(Strings.Get("Settings_WaitTime_None"), 0);

            int saved = _state.Settings.AutoOffSeconds < 0 ? AppConstants.AutoOffFollowWindows : _state.Settings.AutoOffSeconds;
            int index = _waitTimeValues.IndexOf(saved);
            if (index < 0)
            {
                // settings.json を手で書き換えて一覧に無い秒数になっている。勝手に変えず、その値の項目を足して選ぶ
                AddWaitTimeItem(FormatDuration((uint)saved), saved);
                index = _waitTimeValues.Count - 1;
            }

            WaitTimeComboBox.SelectedIndex = index;

            void AddWaitTimeItem(string text, int seconds)
            {
                WaitTimeComboBox.Items.Add(text);
                _waitTimeValues.Add(seconds);
            }
        }

        private void WaitTimeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing || _state?.SubMonitor == null)
                return;

            int index = WaitTimeComboBox.SelectedIndex;
            if (index >= 0 && index < _waitTimeValues.Count)
                _state.SubMonitor.SetAutoOffSeconds(_waitTimeValues[index]);
        }

        /// <summary>秒数を、割り切れる最大の単位で出す（Windows の設定画面と同じ見え方にするため。例: 10 分 / 1 時間）。</summary>
        private static string FormatDuration(uint s) =>
            s % 3600 == 0 ? Strings.Format("Settings_WaitTime_Hours", s / 3600)
            : s % 60 == 0 ? Strings.Format("Settings_WaitTime_Minutes", s / 60)
            : Strings.Format("Settings_WaitTime_Seconds", s);

        // ───────── テスト消灯 ─────────

        private async void TestOffButton_Click(object sender, RoutedEventArgs e)
        {
            if (_state?.SubMonitor == null)
                return;

            // 消灯 → 待機 → 点灯が終わるまでボタンを止める（連打で消灯が重なるのを防ぐ）
            TestOffButton.IsEnabled = false;
            try
            {
                await _state.SubMonitor.RunTestOffAsync();
            }
            finally
            {
                TestOffButton.IsEnabled = true;
                RefreshTargetMonitorText();
            }
        }
    }
}
