using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Markup;
using System.Windows.Threading;

namespace AgentSleepPod
{
    public sealed class MainWindow : Window
    {
        private System.Windows.Markup.INameScope _ns;
        private readonly Dictionary<string, CardRefs> _cards = new Dictionary<string, CardRefs>();
        private StackPanel _famPanel, _batchPanel;
        private TextBlock _txtTotalRam, _txtTotalRamSub, _txtLimited, _txtLimitedSub, _txtManaged, _txtManagedSub, _txtSysCpu, _txtSysMem, _txtSelCount, _txtBatchSummary;
        private Slider _slCpu, _slMem, _slMin;
        private TextBlock _txtCpuVal, _txtMemVal, _txtMinVal;
        private CheckBox _swGlobalAuto, _swAutoWake, _swAutoBusy, _swAutoStart;
        private TextBox _logBox;
        private readonly DispatcherTimer _uiTimer;
        private bool _syncingUi;
        public bool Exiting;

        private sealed class CardRefs
        {
            public Border Root; public CheckBox Cb; public Border Acc, Pill; public TextBlock PillTxt, RamTxt, ProcTxt, CpuTxt, NoteTxt, MngTxt, ModeTxt;
            public ProgressBar Bar; public Button MngBtn, ModeBtn;
        }

        private static Brush B(string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b;
        }
        private static readonly Brush BgCard = B("#FF19212F"), BgHover = B("#FF1F2A3D"), BdNorm = B("#FF28344A"), BdSel = B("#FF3B82F6");
        private static readonly Brush TMain = B("#FFF1F5F9"), TSub = B("#FF94A3B8"), TMuted = B("#FF64748B");
        private static readonly Brush Green = B("#FF34D399"), GreenBg = B("#FF15352C");
        private static readonly Brush Cyan = B("#FF38BDF8"), CyanBg = B("#FF123048");
        private static readonly Brush Purple = B("#FFA78BFA"), PurpleBg = B("#FF282347");
        private static readonly Brush Teal = B("#FF2DD4BF"), TealBg = B("#FF103638");
        private static readonly Brush Amber = B("#FFFBBF24"), AmberBg = B("#FF2B2418");
        private static readonly Brush MngOnBg = B("#FF14385C"), MngOnFg = B("#FF60A5FA"), MngOffBg = B("#FF222D40"), MngOffFg = B("#FF94A3B8");

        public MainWindow(bool startHidden)
        {
            var xd = XamlReader.Parse(GetUiXaml()) as Window;
            // Copy content from parsed template window into self
            this.Title = xd.Title; this.Width = xd.Width; this.Height = xd.Height;
            this.MinWidth = xd.MinWidth; this.MinHeight = xd.MinHeight;
            this.WindowStyle = WindowStyle.None; this.AllowsTransparency = true;
            this.Background = Brushes.Transparent; this.FontFamily = xd.FontFamily;
            this.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            this.Resources.MergedDictionaries.Clear();
            foreach (var kv in xd.Resources.Keys.Cast<object>().ToList()) this.Resources[kv] = xd.Resources[kv];
            _ns = System.Windows.NameScope.GetNameScope(xd);
            this.Content = xd.Content;
            ((FrameworkElement)this.Content).SetValue(FrameworkElement.MarginProperty, new Thickness(8));

            FindControls();
            BuildFamilyCards();
            HookEvents();
            SyncSettingsFromConfig();
            Engine.Logged += OnEngineLogged;
            Log("休眠舱已启动。全局自动托管默认开启：闲置超时自动进入温和效率模式，切回窗口或有任务时自动恢复全速。");

            _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _uiTimer.Tick += (s, e) => SafeUiRefresh();
            _uiTimer.Start();
            SafeUiRefresh();

            Closing += (s, e) =>
            {
                if (!Exiting && !this.IsVisible)
                {
                    // External CloseMainWindow on hidden window -> treat as full exit
                }
                _uiTimer.Stop();
            };
            Closed += (s, e) => { try { Engine.ShutdownAll(); } catch { } try { System.Windows.Application.Current.Shutdown(); } catch { } };

            if (startHidden) { this.WindowState = WindowState.Normal; }
            else { Dispatcher.BeginInvoke(new Action(ShowAndActivate), System.Windows.Threading.DispatcherPriority.Loaded); }
        }

        public void ShowAndActivate()
        {
            Dispatcher.Invoke(() =>
            {
                if (!this.IsVisible) this.Show();
                this.WindowState = WindowState.Normal;
                this.Activate();
                try
                {
                    IntPtr h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                    Native.ShowWindow(h, 5); Native.BringWindowToTop(h); Native.SetForegroundWindow(h);
                }
                catch { }
            });
        }

        public void ShutdownApp()
        {
            Action act = () => { Exiting = true; try { this.Close(); } catch { } try { System.Windows.Application.Current.Shutdown(); } catch { } };
            if (Dispatcher.CheckAccess()) act(); else Dispatcher.Invoke(act);
        }

        private void FindControls()
        {
            _txtTotalRam = (TextBlock)_ns.FindName("TxtTotalRam"); _txtTotalRamSub = (TextBlock)_ns.FindName("TxtTotalRamSub");
            _txtLimited = (TextBlock)_ns.FindName("TxtLimited"); _txtLimitedSub = (TextBlock)_ns.FindName("TxtLimitedSub");
            _txtManaged = (TextBlock)_ns.FindName("TxtManaged"); _txtManagedSub = (TextBlock)_ns.FindName("TxtManagedSub");
            _txtSysCpu = (TextBlock)_ns.FindName("TxtSysCpu"); _txtSysMem = (TextBlock)_ns.FindName("TxtSysMem");
            _txtSelCount = (TextBlock)_ns.FindName("TxtSelCount"); _txtBatchSummary = (TextBlock)_ns.FindName("TxtBatchSummary");
            _slCpu = (Slider)_ns.FindName("SliderCpu"); _slMem = (Slider)_ns.FindName("SliderMem"); _slMin = (Slider)_ns.FindName("SliderMin");
            _txtCpuVal = (TextBlock)_ns.FindName("TxtCpuVal"); _txtMemVal = (TextBlock)_ns.FindName("TxtMemVal"); _txtMinVal = (TextBlock)_ns.FindName("TxtMinVal");
            _swGlobalAuto = (CheckBox)_ns.FindName("SwGlobalAuto"); _swAutoWake = (CheckBox)_ns.FindName("SwAutoWake");
            _swAutoBusy = (CheckBox)_ns.FindName("SwAutoBusy"); _swAutoStart = (CheckBox)_ns.FindName("SwAutoStart");
            _logBox = (TextBox)_ns.FindName("LogBox");
            _famPanel = (StackPanel)_ns.FindName("FamPanel"); _batchPanel = (StackPanel)_ns.FindName("BatchPanel");
        }

        private void SyncSettingsFromConfig()
        {
            _syncingUi = true;
            var c = Engine.Config;
            _slCpu.Value = c.CpuQuotaPct; _slMem.Value = c.MemCapMb; _slMin.Value = c.IdleMinutes;
            _swGlobalAuto.IsChecked = c.AutoHostEnabled; _swAutoWake.IsChecked = c.AutoWakeOnForeground;
            _swAutoBusy.IsChecked = c.AutoReleaseOnBusyCpu; _swAutoStart.IsChecked = c.StartWithWindows;
            UpdateSliderLabels();
            _syncingUi = false;
        }

        private void SaveSettings()
        {
            if (_syncingUi) return;
            UpdateSliderLabels();
            Engine.UpdateSettings((int)_slMin.Value, (int)_slMem.Value, (int)_slCpu.Value,
                Engine.Config.DefaultAutoMode, (bool)_swAutoWake.IsChecked, (bool)_swAutoBusy.IsChecked, (bool)_swAutoStart.IsChecked);
        }

        private void UpdateSliderLabels()
        {
            _txtCpuVal.Text = ((int)_slCpu.Value) + "%";
            _txtMemVal.Text = ((int)_slMem.Value) + " MB";
            _txtMinVal.Text = ((int)_slMin.Value) + " 分钟";
        }

        private void HookEvents()
        {
            ((Border)_ns.FindName("TitleBar")).MouseLeftButtonDown += (s, e) => { if (e.LeftButton == MouseButtonState.Pressed) try { DragMove(); } catch { } };
            ((Button)_ns.FindName("BtnMin")).Click += (s, e) => { this.Hide(); };
            ((Button)_ns.FindName("BtnClose")).Click += (s, e) => { this.Hide(); };
            ((Thumb)_ns.FindName("ResizeThumb")).DragDelta += (s, e) =>
            {
                Width = Math.Max(MinWidth, Width + e.HorizontalChange);
                Height = Math.Max(MinHeight, Height + e.VerticalChange);
            };

            _slCpu.ValueChanged += (s, e) => SaveSettings();
            _slMem.ValueChanged += (s, e) => SaveSettings();
            _slMin.ValueChanged += (s, e) => SaveSettings();
            _swGlobalAuto.Click += (s, e) => { Engine.ToggleGlobalAuto((bool)_swGlobalAuto.IsChecked); };
            _swAutoWake.Click += (s, e) => SaveSettings();
            _swAutoBusy.Click += (s, e) => SaveSettings();
            _swAutoStart.Click += (s, e) => SaveSettings();

            ((Button)_ns.FindName("BtnQos")).Click += (s, e) => RunOnSelected(k => Engine.ApplyManual(new[] { k }, "EcoQos"));
            ((Button)_ns.FindName("BtnEco")).Click += (s, e) => RunOnSelected(k => Engine.ApplyManual(new[] { k }, "Eco"));
            ((Button)_ns.FindName("BtnFrz")).Click += (s, e) => ConfirmFreezeAndRun();
            ((Button)_ns.FindName("BtnWake")).Click += (s, e) => RunOnSelected(k => Engine.RestoreManual(new[] { k }));
            ((Button)_ns.FindName("BtnAllWake")).Click += (s, e) => { Engine.RestoreAll(); Log("已全部放出恢复正常。"); };
            ((Button)_ns.FindName("BtnSelAll")).Click += (s, e) => { SetFamChecks(true); };
            ((Button)_ns.FindName("BtnSelNone")).Click += (s, e) => { SetFamChecks(false); };
            ((Button)_ns.FindName("BtnExitAll")).Click += (s, e) => ShutdownApp();

            ((Button)_ns.FindName("BtnHostIdleBatches")).Click += (s, e) =>
            {
                var snap = Engine.Current;
                var targets = snap.Groups.Where(g => g.Kind == "Batch" && g.Mode == "Normal" && g.CpuCores < 0.2).Select(g => g.Key).ToList();
                if (targets.Count == 0) { Log("当前没有空闲且未托管的 WorkBuddy 子进程批次。"); return; }
                Engine.ApplyManual(targets, Engine.Config.DefaultAutoMode);
                Log($"已手动托管 {targets.Count} 个空闲子进程批次。");
            };
            ((Button)_ns.FindName("BtnWakeAllBatches")).Click += (s, e) =>
            {
                var targets = Engine.Current.Groups.Where(g => g.Kind == "Batch").Select(g => g.Key).ToList();
                Engine.RestoreManual(targets);
                Log("所有 WorkBuddy 子进程批次已恢复满速。");
            };
        }

        private void RunOnSelected(Action<string> act)
        {
            foreach (var k in SelectedFamilyKeys()) act(k);
        }
        private List<string> SelectedFamilyKeys()
        {
            var list = new List<string>();
            foreach (var kv in _cards)
                if (kv.Key.StartsWith("F_") && kv.Value.Cb.IsEnabled && (bool)kv.Value.Cb.IsChecked) list.Add(kv.Key.Substring(2));
            return list;
        }
        private void SetFamChecks(bool on)
        {
            foreach (var kv in _cards) if (kv.Key.StartsWith("F_") && kv.Value.Cb.IsEnabled) kv.Value.Cb.IsChecked = on;
        }

        private void ConfirmFreezeAndRun()
        {
            var sel = SelectedFamilyKeys();
            if (sel.Count == 0) { Log("请先点击勾选要深度冻结的 Agent 卡片。"); return; }
            var cur = Engine.Current.Groups.Where(g => sel.Contains(g.Key) && g.CpuCores > 0.4).ToList();
            if (cur.Count > 0)
            {
                string names = string.Join("、", cur.Select(x => x.Label));
                if (!ConfirmBox("冻结确认", $"以下 Agent 当前 CPU 占用较高（{names}），可能正在跑任务。深度冻结会暂停它的任务，确定继续吗？")) return;
            }
            Engine.ApplyManual(sel, "Frozen");
        }

        private static TextBlock Txt(string t, double sz, Brush br, string weight = "Normal")
        {
            var x = new TextBlock { Text = t, FontSize = sz, Foreground = br };
            if (weight != "Normal") x.FontWeight = (FontWeight)new FontWeightConverter().ConvertFromString(weight);
            return x;
        }

        private void BuildFamilyCards()
        {
            foreach (var f in Engine.DefaultFamilies())
            {
                string ck = "F_" + f.Key;
                var card = MakeCardShell(f.Badge, f.Label, f.Sub, out var cb, out var acc, out var pill, out var pillTxt,
                    out var ramTxt, out var procTxt, out var cpuTxt, out var bar, out var noteTxt, out var mngBtn, out var mngTxt,
                    out Button modeBtn, out TextBlock modeTxt, hasModeBtn: true);

                if (f.ProtectUi)
                {
                    cb.IsEnabled = false;
                    var c = Engine.Config;
                    mngTxt.Text = "主程序保护"; mngBtn.Background = AmberBg; mngTxt.Foreground = Amber;
                    modeTxt.Text = "见批次页"; modeBtn.IsEnabled = false; modeBtn.Opacity = 0.5;
                }
                else
                {
                    cb.IsEnabled = true;
                    FamilyRule rule;
                    string mode = c_famMode(f.Key, out rule);
                    UpdateModeBtn(modeTxt, mode);
                }

                cb.Checked += (s, e) => { card.BorderBrush = BdSel; acc.Opacity = 1.0; };
                cb.Unchecked += (s, e) => { card.BorderBrush = BdNorm; if (!IsCardLimited(ck)) acc.Opacity = 0.0; };
                mngBtn.Click += (s, e) =>
                {
                    e.Handled = true;
                    if (f.ProtectUi) return;
                    bool cur = Engine.Current.Groups.FirstOrDefault(g => g.Key == f.Key)?.Managed ?? false;
                    Engine.SetGroupManaged(f.Key, !cur, "Family");
                };
                modeBtn.Click += (s, e) =>
                {
                    e.Handled = true;
                    string cur = Engine.Config.Families[f.Key].Mode ?? "Global";
                    string next = cur == "Global" ? "EcoQos" : cur == "EcoQos" ? "Eco" : cur == "Eco" ? "Frozen" : "Global";
                    Engine.SetFamilyMode(f.Key, next);
                    UpdateModeBtn(modeTxt, next);
                    Log($"{f.Label} 的托管策略设为：{ModeLabel(next)}");
                };

                _famPanel.Children.Add(card);
                _cards[ck] = new CardRefs { Root = card, Cb = cb, Acc = acc, Pill = pill, PillTxt = pillTxt, RamTxt = ramTxt, ProcTxt = procTxt, CpuTxt = cpuTxt, Bar = bar, NoteTxt = noteTxt, MngBtn = mngBtn, MngTxt = mngTxt, ModeBtn = modeBtn, ModeTxt = modeTxt };
            }
        }
        private string c_famMode(string k, out FamilyRule r) { Engine.Config.Families.TryGetValue(k, out r); return r?.Mode ?? "Global"; }

        private Border MakeCardShell(string badge, string label, string sub,
            out CheckBox cbOut, out Border acc, out Border pill, out TextBlock pillTxt,
            out TextBlock ramTxt, out TextBlock procTxt, out TextBlock cpuTxt, out ProgressBar bar,
            out TextBlock noteTxt, out Button mngBtn, out TextBlock mngTxt,
            out Button modeBtn, out TextBlock modeTxt, bool hasModeBtn)
        {
            var card = new Border { CornerRadius = new CornerRadius(12), Background = BgCard, BorderBrush = BdNorm, BorderThickness = new Thickness(1), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 8), Cursor = Cursors.Hand };
            var grid = new Grid();
            foreach (string w in new[] { "4", "30", "206", "104", "142", "126", "*", hasModeBtn ? "150" : "150" })
            {
                var cd = new ColumnDefinition();
                if (w == "*") cd.Width = new GridLength(1, GridUnitType.Star); else cd.Width = new GridLength(double.Parse(w));
                grid.ColumnDefinitions.Add(cd);
            }

            acc = new Border { Width = 4, CornerRadius = new CornerRadius(2), Background = B("#FF3B82F6"), Margin = new Thickness(0, 2, 0, 2), Opacity = 0.0 };
            Grid.SetColumn(acc, 0); grid.Children.Add(acc);

            var cbL = new CheckBox { Style = (Style)Resources["CardCheck"], IsHitTestVisible = false, Margin = new Thickness(2, 0, 7, 0) };
            Grid.SetColumn(cbL, 1); grid.Children.Add(cbL);

            var namePanel = new StackPanel();
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };
            var av = new Border { Width = 25, Height = 25, CornerRadius = new CornerRadius(7), Background = B("#FF23324D") };
            var avTxt = Txt(badge, 11, B("#FF93C5FD"), "Bold"); avTxt.HorizontalAlignment = HorizontalAlignment.Center; avTxt.VerticalAlignment = VerticalAlignment.Center;
            av.Child = avTxt; nameRow.Children.Add(av);
            var lbl = Txt(label, 14, TMain, "SemiBold"); lbl.Margin = new Thickness(9, 0, 0, 0); lbl.VerticalAlignment = VerticalAlignment.Center;
            nameRow.Children.Add(lbl); namePanel.Children.Add(nameRow);
            namePanel.Children.Add(Txt(sub, 11, TMuted));
            Grid.SetColumn(namePanel, 2); grid.Children.Add(namePanel);

            pill = new Border { CornerRadius = new CornerRadius(10), Width = 88, Padding = new Thickness(0, 4, 0, 4), HorizontalAlignment = HorizontalAlignment.Left, Background = GreenBg };
            pillTxt = Txt("正常", 12, Green, "SemiBold"); pillTxt.HorizontalAlignment = HorizontalAlignment.Center;
            pill.Child = pillTxt;
            var pw = new StackPanel(); pw.Children.Add(pill);
            Grid.SetColumn(pw, 3); grid.Children.Add(pw);

            var rp = new StackPanel();
            ramTxt = Txt("0 MB", 14, TMain, "SemiBold"); procTxt = Txt("0 个进程", 11, TMuted); procTxt.Margin = new Thickness(0, 2, 0, 0);
            rp.Children.Add(ramTxt); rp.Children.Add(procTxt);
            Grid.SetColumn(rp, 4); grid.Children.Add(rp);

            var cp = new StackPanel();
            cpuTxt = Txt("0.00 核", 12, TSub);
            bar = new ProgressBar { Style = (Style)Resources["MiniBar"], Minimum = 0, Maximum = 200, Height = 5, Margin = new Thickness(0, 7, 16, 0) };
            cp.Children.Add(cpuTxt); cp.Children.Add(bar);
            Grid.SetColumn(cp, 5); grid.Children.Add(cp);

            noteTxt = Txt("", 12, TSub); noteTxt.VerticalAlignment = VerticalAlignment.Center; noteTxt.TextWrapping = TextWrapping.Wrap; noteTxt.Margin = new Thickness(4, 0, 10, 0);
            Grid.SetColumn(noteTxt, 6); grid.Children.Add(noteTxt);

            var rightStack = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            if (hasModeBtn)
            {
                modeBtn = MakePillBtn(84, out modeTxt);
                modeBtn.Margin = new Thickness(0, 0, 8, 0);
                modeTxt.Text = "跟随全局"; modeTxt.Foreground = TSub; modeBtn.Background = MngOffBg;
                rightStack.Children.Add(modeBtn);
            }
            else { modeBtn = new Button(); modeTxt = new TextBlock(); }

            mngBtn = MakePillBtn(hasModeBtn ? 64 : 86, out mngTxt);
            mngTxt.Text = "托管 · 开"; mngTxt.Foreground = MngOnFg; mngBtn.Background = MngOnBg;
            rightStack.Children.Add(mngBtn);
            Grid.SetColumn(rightStack, 7); grid.Children.Add(rightStack);

            cbOut = cbL;
            card.Child = grid;
            card.MouseLeftButtonUp += (s, e) => { if (cbL.IsEnabled) cbL.IsChecked = !(bool)cbL.IsChecked; };
            card.MouseEnter += (s, e) => { card.Background = BgHover; if (!(bool)cbL.IsChecked) card.BorderBrush = BdSel; };
            card.MouseLeave += (s, e) => { card.Background = BgCard; card.BorderBrush = (bool)cbL.IsChecked ? BdSel : BdNorm; };
            return card;
        }

        private static Button MakePillBtn(double w, out TextBlock txt)
        {
            var b = new Button { Width = w, Height = 30, Cursor = Cursors.Hand, BorderThickness = new Thickness(0), FocusVisualStyle = null, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            b.Template = (ControlTemplate)XamlReader.Parse("<ControlTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" TargetType=\"Button\"><Border Background=\"{TemplateBinding Background}\" CornerRadius=\"15\"><ContentPresenter HorizontalAlignment=\"Center\" VerticalAlignment=\"Center\"/></Border><ControlTemplate.Triggers><Trigger Property=\"IsMouseOver\" Value=\"True\"><Setter Property=\"Opacity\" Value=\"0.82\"/></Trigger></ControlTemplate.Triggers></ControlTemplate>");
            txt = Txt("托管", 11, MngOnFg, "SemiBold"); txt.HorizontalAlignment = HorizontalAlignment.Center;
            b.Content = txt;
            return b;
        }

        private bool IsCardLimited(string ck)
        {
            string key = ck.StartsWith("F_") ? ck.Substring(2) : ck;
            var g = Engine.Current.Groups.FirstOrDefault(x => x.Key == key);
            return g != null && g.Mode != "Normal";
        }

        private static string ModeLabel(string m)
        {
            switch (m) { case "EcoQos": return "温和效率"; case "Eco": return "节能限流"; case "Frozen": return "深度冻结"; default: return "跟随全局"; }
        }
        private static void UpdateModeBtn(TextBlock tb, string mode)
        {
            tb.Text = ModeLabel(mode);
            tb.Foreground = mode == "Global" ? TSub : mode == "EcoQos" ? Teal : mode == "Eco" ? Cyan : Purple;
        }

        // Sync dynamic batch cards
        private void SyncBatchCards(EngineSnapshot snap)
        {
            var batches = snap.Groups.Where(g => g.Kind == "Batch").ToList();
            var want = new HashSet<string>(batches.Select(b => b.Key));
            foreach (string key in _cards.Keys.Where(k => k.StartsWith("B_") && !want.Contains(k.Substring(2))).ToList())
            {
                _batchPanel.Children.Remove(_cards[key].Root);
                _cards.Remove(key);
            }
            foreach (var b in batches)
            {
                string ck = "B_" + b.Key;
                if (!_cards.ContainsKey(ck))
                {
                    var card = MakeCardShell(b.Badge, b.Label, b.Sub, out var cb, out var acc, out var pill, out var pillTxt,
                        out var ramTxt, out var procTxt, out var cpuTxt, out var bar, out var noteTxt, out var mngBtn, out var mngTxt,
                        out Button mb, out TextBlock mt, hasModeBtn: false);
                    cb.IsEnabled = false; cb.Visibility = Visibility.Hidden;
                    string bkey = b.Key;
                    mngBtn.Click += (s, e) => { e.Handled = true; bool cur = Engine.Current.Groups.FirstOrDefault(g => g.Key == bkey)?.Managed ?? false; Engine.SetGroupManaged(bkey, !cur, "Batch"); };
                    card.MouseLeftButtonUp += (s, e) => { }; // avoid toggle on cards without checkbox
                    // Double-click or separate release? Make card single-click toggle Managed? Keep manage button + right-click release
                    card.ToolTip = "右侧开关控制是否自动托管此批次。点「放出所选」请使用顶部按钮。";
                    // Add a small release action via right click
                    card.MouseRightButtonUp += (s, e) => { Engine.RestoreManual(new[] { bkey }); e.Handled = true; };

                    _cards[ck] = new CardRefs { Root = card, Cb = cb, Acc = acc, Pill = pill, PillTxt = pillTxt, RamTxt = ramTxt, ProcTxt = procTxt, CpuTxt = cpuTxt, Bar = bar, NoteTxt = noteTxt, MngBtn = mngBtn, MngTxt = mngTxt };
                    _batchPanel.Children.Insert(Math.Min(batches.IndexOf(b), _batchPanel.Children.Count), card);
                }
                // Sync sub label (proc counts)
                var u = _cards[ck];
                UpdateGroupCard(u, b, showBatchMode: true);
            }
            _txtBatchSummary.Text = batches.Count == 0
                ? "当前未检测到正在运行的 WorkBuddy MCP 子进程批次"
                : $"检测到 {batches.Count} 批子进程 · 合计 {batches.Sum(x => x.RamBytes) / 1024 / 1024:N0} MB（闲置批次超过设定时间会自动压低内存和优先级，有任务时自动恢复满速）";
        }

        private void SafeUiRefresh()
        {
            try
            {
                var snap = Engine.Current;
                if (snap == null) return;
                _txtTotalRam.Text = snap.TotalAgentRam >= 1024 * 1024 * 1024 ? (snap.TotalAgentRam / 1024.0 / 1024.0 / 1024.0).ToString("0.00") + " GB" : (snap.TotalAgentRam / 1024 / 1024) + " MB";
                _txtTotalRamSub.Text = $"{snap.TotalAgentProcs} 个进程（含子进程与 MCP 批次）";
                _txtLimited.Text = snap.LimitedCount + " 项";
                long savedMb = snap.SavedEstBytes / 1024 / 1024;
                _txtLimitedSub.Text = snap.LimitedCount == 0 ? "所有项目全速运行中" : (savedMb > 20 ? $"超出硬限部分已压低约 {savedMb} MB" : "已启用后台效率限制");
                _txtManaged.Text = snap.ManagedCount + " 项托管";
                _txtManagedSub.Text = _swGlobalAuto.IsChecked == true ? $"自动托管已开启 · 闲置 {((int)_slMin.Value)} 分钟收回" : "全局自动托管已暂停（当前限制不变）";
                _txtSysCpu.Text = "CPU " + ((int)Math.Round(snap.SysCpuPct)) + "%";
                _txtSysCpu.Foreground = snap.SysCpuPct < 35 ? Green : snap.SysCpuPct < 70 ? Amber : B("#FFF87171");
                _txtSysMem.Text = $"可用物理内存 {snap.FreePhysGb:0.0} GB";

                // Sync global switch without recursion
                _syncingUi = true;
                if (_swGlobalAuto.IsChecked != Engine.Config.AutoHostEnabled) _swGlobalAuto.IsChecked = Engine.Config.AutoHostEnabled;
                _syncingUi = false;

                foreach (var g in snap.Groups.Where(x => x.Kind == "Family"))
                {
                    string ck = "F_" + g.Key;
                    if (_cards.ContainsKey(ck)) UpdateGroupCard(_cards[ck], g, false);
                }
                SyncBatchCards(snap);

                int selCnt = _cards.Count(kv => kv.Key.StartsWith("F_") && (bool)kv.Value.Cb.IsChecked);
                _txtSelCount.Text = selCnt.ToString();
            }
            catch (Exception ex) { Log("界面刷新保护：" + ex.Message); }
        }

        private void UpdateGroupCard(CardRefs u, GroupSnapshot g, bool showBatchMode)
        {
            u.RamTxt.Text = g.RamBytes >= 1024 * 1024 * 1024 ? (g.RamBytes / 1024.0 / 1024.0 / 1024.0).ToString("0.00") + " GB" : $"{g.RamBytes / 1024 / 1024:N0} MB";
            u.ProcTxt.Text = g.ProcCount + " 个进程";
            u.CpuTxt.Text = g.CpuCores.ToString("0.00") + " 核";
            u.Bar.Value = Math.Min(200, g.CpuCores * 100);
            u.NoteTxt.Text = g.Note;

            switch (g.Mode)
            {
                case "EcoQos": u.PillTxt.Text = "温和效率"; u.PillTxt.Foreground = Teal; u.Pill.Background = TealBg; u.Acc.Background = Teal; u.Acc.Opacity = 1.0; u.NoteTxt.Foreground = Teal; break;
                case "Eco": u.PillTxt.Text = "节能限流"; u.PillTxt.Foreground = Cyan; u.Pill.Background = CyanBg; u.Acc.Background = Cyan; u.Acc.Opacity = 1.0; u.NoteTxt.Foreground = Cyan; break;
                case "Frozen": u.PillTxt.Text = "深度冻结"; u.PillTxt.Foreground = Purple; u.Pill.Background = PurpleBg; u.Acc.Background = Purple; u.Acc.Opacity = 1.0; u.NoteTxt.Foreground = Purple; break;
                default:
                    u.PillTxt.Text = g.IsProtectedUi ? "已保护" : "正常";
                    u.PillTxt.Foreground = g.IsProtectedUi ? Amber : Green; u.Pill.Background = g.IsProtectedUi ? AmberBg : GreenBg;
                    u.Acc.Background = B("#FF3B82F6");
                    if (u.Cb.IsEnabled && (bool)u.Cb.IsChecked) u.Acc.Opacity = 1.0; else u.Acc.Opacity = 0.0;
                    u.NoteTxt.Foreground = g.IsProtectedUi ? Amber : TSub;
                    break;
            }
            u.Bar.Foreground = u.Acc.Background;

            if (g.IsProtectedUi)
            {
                u.MngTxt.Text = "主程序保护"; u.MngTxt.Foreground = Amber; u.MngBtn.Background = AmberBg;
            }
            else if (g.Managed)
            {
                u.MngTxt.Text = "托管 · 开"; u.MngTxt.Foreground = MngOnFg; u.MngBtn.Background = MngOnBg;
            }
            else
            {
                u.MngTxt.Text = "托管 · 关"; u.MngTxt.Foreground = MngOffFg; u.MngBtn.Background = MngOffBg;
            }
        }

        private void OnEngineLogged(string line)
        {
            try { Dispatcher.BeginInvoke(new Action(() => LogLine(line))); } catch { }
        }
        private void Log(string msg) { LogLine(DateTime.Now.ToString("HH:mm:ss") + "   " + msg); }
        private void LogLine(string line)
        {
            if (_logBox == null) return;
            try
            {
                _logBox.AppendText(line + Environment.NewLine);
                if (_logBox.LineCount > 250) { _logBox.Clear(); }
                _logBox.ScrollToEnd();
            }
            catch { }
        }

        private bool ConfirmBox(string title, string msg)
        {
            var w = (Window)XamlReader.Parse(GetConfirmXaml(title, msg));
            w.Owner = this;
            bool ok = false;
            ((Button)w.FindName("BtnOk")).Click += (s, e) => { ok = true; w.Close(); };
            ((Button)w.FindName("BtnNo")).Click += (s, e) => { w.Close(); };
            w.MouseLeftButtonDown += (s, e) => { try { w.DragMove(); } catch { } };
            w.ShowDialog();
            return ok;
        }

        private static string GetConfirmXaml(string title, string msg)
        {
            string escT = System.Security.SecurityElement.Escape(title);
            string escM = System.Security.SecurityElement.Escape(msg);
            return $"<Window xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" Width=\"460\" Height=\"225\" WindowStartupLocation=\"CenterOwner\" WindowStyle=\"None\" AllowsTransparency=\"True\" Background=\"Transparent\" ResizeMode=\"NoResize\" Topmost=\"True\">" +
                   $"<Border CornerRadius=\"14\" Background=\"#FF19212F\" BorderBrush=\"#FF38BDF8\" BorderThickness=\"1.5\" Margin=\"6\" Padding=\"22,18\"><StackPanel>" +
                   $"<TextBlock Text=\"{escT}\" FontSize=\"16\" FontWeight=\"Bold\" Foreground=\"#FFF1F5F9\" FontFamily=\"Microsoft YaHei UI\"/>" +
                   $"<TextBlock Text=\"{escM}\" FontSize=\"13\" Foreground=\"#FFCBD5E1\" TextWrapping=\"Wrap\" Margin=\"0,12,0,0\" FontFamily=\"Microsoft YaHei UI\" LineHeight=\"22\"/>" +
                   $"<StackPanel Orientation=\"Horizontal\" HorizontalAlignment=\"Right\" Margin=\"0,20,0,0\">" +
                   $"<Button x:Name=\"BtnNo\" Content=\"取消\" Width=\"84\" Height=\"34\" Background=\"#FF2A364B\" Foreground=\"White\" BorderThickness=\"0\" FontFamily=\"Microsoft YaHei UI\" Cursor=\"Hand\"/>" +
                   $"<Button x:Name=\"BtnOk\" Content=\"继续冻结\" Width=\"108\" Height=\"34\" Background=\"#FF0284C7\" Foreground=\"White\" BorderThickness=\"0\" FontFamily=\"Microsoft YaHei UI\" Cursor=\"Hand\" Margin=\"10,0,0,0\"/>" +
                   $"</StackPanel></StackPanel></Border></Window>";
        }

        private static string GetUiXaml()
        {
            return @"
<Window xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
  Title='Agent 休眠舱' Width='1140' Height='970' MinWidth='1000' MinHeight='840' WindowStartupLocation='CenterScreen'
  WindowStyle='None' AllowsTransparency='True' Background='Transparent' FontFamily='Microsoft YaHei UI, Segoe UI'>
  <Window.Resources>
    <ControlTemplate x:Key='BtnTpl' TargetType='Button'>
      <Border Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}' CornerRadius='{TemplateBinding Tag}'>
        <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center' Margin='{TemplateBinding Padding}'/>
      </Border>
    </ControlTemplate>
    <Style x:Key='BtnBlue' TargetType='Button'>
      <Setter Property='Height' Value='38'/><Setter Property='MinWidth' Value='108'/><Setter Property='Padding' Value='15,0'/><Setter Property='FontSize' Value='13'/><Setter Property='FontWeight' Value='SemiBold'/>
      <Setter Property='Foreground' Value='White'/><Setter Property='Background' Value='#FF2563EB'/><Setter Property='Cursor' Value='Hand'/><Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Tag' Value='10'/><Setter Property='Template' Value='{StaticResource BtnTpl}'/>
      <Style.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter Property='Background' Value='#FF3B82F6'/></Trigger></Style.Triggers>
    </Style>
    <Style x:Key='BtnTeal' TargetType='Button'>
      <Setter Property='Height' Value='38'/><Setter Property='MinWidth' Value='108'/><Setter Property='Padding' Value='15,0'/><Setter Property='FontSize' Value='13'/><Setter Property='FontWeight' Value='SemiBold'/>
      <Setter Property='Foreground' Value='#FFE6FFFA'/><Setter Property='Background' Value='#FF0F766E'/><Setter Property='Cursor' Value='Hand'/><Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Tag' Value='10'/><Setter Property='Template' Value='{StaticResource BtnTpl}'/>
      <Style.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter Property='Background' Value='#FF14B8A6'/></Trigger></Style.Triggers>
    </Style>
    <Style x:Key='BtnIce' TargetType='Button'>
      <Setter Property='Height' Value='38'/><Setter Property='MinWidth' Value='108'/><Setter Property='Padding' Value='15,0'/><Setter Property='FontSize' Value='13'/><Setter Property='FontWeight' Value='SemiBold'/>
      <Setter Property='Foreground' Value='White'/><Setter Property='Background' Value='#FF0284C7'/><Setter Property='Cursor' Value='Hand'/><Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Tag' Value='10'/><Setter Property='Template' Value='{StaticResource BtnTpl}'/>
      <Style.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter Property='Background' Value='#FF0EA5E9'/></Trigger></Style.Triggers>
    </Style>
    <Style x:Key='BtnGreen' TargetType='Button'>
      <Setter Property='Height' Value='38'/><Setter Property='MinWidth' Value='108'/><Setter Property='Padding' Value='15,0'/><Setter Property='FontSize' Value='13'/><Setter Property='FontWeight' Value='SemiBold'/>
      <Setter Property='Foreground' Value='White'/><Setter Property='Background' Value='#FF059669'/><Setter Property='Cursor' Value='Hand'/><Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Tag' Value='10'/><Setter Property='Template' Value='{StaticResource BtnTpl}'/>
      <Style.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter Property='Background' Value='#FF10B981'/></Trigger></Style.Triggers>
    </Style>
    <Style x:Key='BtnGhost' TargetType='Button'>
      <Setter Property='Height' Value='38'/><Setter Property='MinWidth' Value='96'/><Setter Property='Padding' Value='14,0'/><Setter Property='FontSize' Value='13'/>
      <Setter Property='Foreground' Value='#FFE2E8F0'/><Setter Property='Background' Value='#FF232F45'/><Setter Property='BorderBrush' Value='#FF334155'/><Setter Property='BorderThickness' Value='1'/>
      <Setter Property='Cursor' Value='Hand'/><Setter Property='FocusVisualStyle' Value='{x:Null}'/><Setter Property='Tag' Value='10'/><Setter Property='Template' Value='{StaticResource BtnTpl}'/>
      <Style.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter Property='Background' Value='#FF2E3D59'/></Trigger></Style.Triggers>
    </Style>
    <Style x:Key='BtnRedGhost' TargetType='Button' BasedOn='{StaticResource BtnGhost}'>
      <Setter Property='Foreground' Value='#FFFCA5A5'/><Setter Property='Background' Value='#FF2A1E26'/>
      <Style.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter Property='Background' Value='#FF451E29'/></Trigger></Style.Triggers>
    </Style>
    <Style x:Key='BtnTiny' TargetType='Button'>
      <Setter Property='Height' Value='27'/><Setter Property='Padding' Value='10,0'/><Setter Property='FontSize' Value='12'/>
      <Setter Property='Foreground' Value='#FF94A3B8'/><Setter Property='Background' Value='#FF202B3E'/><Setter Property='Cursor' Value='Hand'/>
      <Setter Property='FocusVisualStyle' Value='{x:Null}'/><Setter Property='Tag' Value='7'/><Setter Property='Template' Value='{StaticResource BtnTpl}'/>
      <Style.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter Property='Background' Value='#FF2E3C56'/><Setter Property='Foreground' Value='#FFF1F5F9'/></Trigger></Style.Triggers>
    </Style>
    <Style x:Key='WinBtn' TargetType='Button'>
      <Setter Property='Width' Value='42'/><Setter Property='Height' Value='32'/><Setter Property='FontSize' Value='13'/>
      <Setter Property='Foreground' Value='#FF94A3B8'/><Setter Property='Background' Value='Transparent'/><Setter Property='Cursor' Value='Hand'/>
      <Setter Property='FocusVisualStyle' Value='{x:Null}'/><Setter Property='Tag' Value='7'/><Setter Property='Template' Value='{StaticResource BtnTpl}'/>
      <Style.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter Property='Background' Value='#FF2B3850'/><Setter Property='Foreground' Value='White'/></Trigger></Style.Triggers>
    </Style>
    <Style x:Key='CardCheck' TargetType='CheckBox'>
      <Setter Property='Width' Value='20'/><Setter Property='Height' Value='20'/><Setter Property='VerticalAlignment' Value='Center'/><Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Template'>
        <Setter.Value><ControlTemplate TargetType='CheckBox'>
          <Border x:Name='Bd' CornerRadius='6' Background='#FF121A28' BorderBrush='#FF475569' BorderThickness='1.5'>
            <Path x:Name='Tick' Data='M4,10 L8.5,14.5 L16.5,6.5' Stroke='White' StrokeThickness='2.2' StrokeStartLineCap='Round' StrokeEndLineCap='Round' StrokeLineJoin='Round' HorizontalAlignment='Center' VerticalAlignment='Center' Visibility='Collapsed'/>
          </Border>
          <ControlTemplate.Triggers><Trigger Property='IsChecked' Value='True'>
            <Setter TargetName='Bd' Property='Background' Value='#FF3B82F6'/><Setter TargetName='Bd' Property='BorderBrush' Value='#FF60A5FA'/><Setter TargetName='Tick' Property='Visibility' Value='Visible'/>
          </Trigger></ControlTemplate.Triggers>
        </ControlTemplate></Setter.Value>
      </Setter>
    </Style>
    <Style x:Key='Sw' TargetType='CheckBox'>
      <Setter Property='Cursor' Value='Hand'/><Setter Property='FocusVisualStyle' Value='{x:Null}'/><Setter Property='Foreground' Value='#FFE2E8F0'/><Setter Property='FontSize' Value='13'/>
      <Setter Property='Template'>
        <Setter.Value><ControlTemplate TargetType='CheckBox'>
          <Grid><Grid.ColumnDefinitions><ColumnDefinition Width='Auto'/><ColumnDefinition Width='*'/></Grid.ColumnDefinitions>
            <Border x:Name='Track' Grid.Column='0' Width='40' Height='22' CornerRadius='11' Background='#FF334155' VerticalAlignment='Center'>
              <Ellipse x:Name='Knob' Width='16' Height='16' Fill='White' HorizontalAlignment='Left' Margin='3,0,0,0'/>
            </Border>
            <ContentPresenter Grid.Column='1' VerticalAlignment='Center' Margin='10,0,0,0'/>
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property='IsChecked' Value='True'><Setter TargetName='Track' Property='Background' Value='#FF2563EB'/><Setter TargetName='Knob' Property='Margin' Value='21,0,0,0'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate></Setter.Value>
      </Setter>
    </Style>
    <Style x:Key='Sl' TargetType='Slider'>
      <Setter Property='Height' Value='26'/><Setter Property='Minimum' Value='0'/><Setter Property='Maximum' Value='100'/><Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Template'>
        <Setter.Value><ControlTemplate TargetType='Slider'>
          <Grid VerticalAlignment='Center' Height='26'>
            <Border Height='5' CornerRadius='2.5' Background='#FF2A364B' VerticalAlignment='Center'/>
            <Track x:Name='PART_Track' VerticalAlignment='Center'>
              <Track.DecreaseRepeatButton><RepeatButton Command='Slider.DecreaseLarge' Focusable='False'><RepeatButton.Template><ControlTemplate TargetType='RepeatButton'><Border Height='5' CornerRadius='2.5' Background='#FF3B82F6'/></ControlTemplate></RepeatButton.Template></RepeatButton></Track.DecreaseRepeatButton>
              <Track.Thumb><Thumb><Thumb.Template><ControlTemplate TargetType='Thumb'><Border Width='16' Height='16' CornerRadius='8' Background='White' BorderBrush='#FF3B82F6' BorderThickness='3'/></ControlTemplate></Thumb.Template></Thumb></Track.Thumb>
              <Track.IncreaseRepeatButton><RepeatButton Command='Slider.IncreaseLarge' Focusable='False'><RepeatButton.Template><ControlTemplate TargetType='RepeatButton'><Border Height='5' Background='Transparent'/></ControlTemplate></RepeatButton.Template></RepeatButton></Track.IncreaseRepeatButton>
            </Track>
          </Grid>
        </ControlTemplate></Setter.Value>
      </Setter>
    </Style>
    <Style x:Key='MiniBar' TargetType='ProgressBar'>
      <Setter Property='Foreground' Value='#FF3B82F6'/>
      <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ProgressBar'>
        <Grid><Border x:Name='PART_Track' CornerRadius='3' Background='#FF263248'/><Border x:Name='PART_Indicator' CornerRadius='3' Background='{TemplateBinding Foreground}' HorizontalAlignment='Left'/></Grid>
      </ControlTemplate></Setter.Value></Setter>
    </Style>
    <Style x:Key='DarkTab' TargetType='TabItem'>
      <Setter Property='Foreground' Value='#FF94A3B8'/><Setter Property='FontSize' Value='14'/><Setter Property='FontWeight' Value='SemiBold'/><Setter Property='Cursor' Value='Hand'/><Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='TabItem'>
        <Border x:Name='Bd' Background='#FF182130' BorderBrush='#FF28344A' BorderThickness='1' CornerRadius='10' Padding='16,8' Margin='0,0,8,6'>
          <ContentPresenter ContentSource='Header' HorizontalAlignment='Center' VerticalAlignment='Center'/>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property='IsSelected' Value='True'><Setter TargetName='Bd' Property='Background' Value='#FF1E3358'/><Setter TargetName='Bd' Property='BorderBrush' Value='#FF3B82F6'/><Setter Property='Foreground' Value='#FFF1F5F9'/></Trigger>
          <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='Background' Value='#FF22314B'/></Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate></Setter.Value></Setter>
    </Style>
    <Style TargetType='ScrollBar'>
      <Setter Property='Width' Value='8'/><Setter Property='Background' Value='Transparent'/>
      <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ScrollBar'>
        <Grid Background='Transparent'><Track x:Name='PART_Track' IsDirectionReversed='True'><Track.Thumb><Thumb><Thumb.Template><ControlTemplate TargetType='Thumb'><Border CornerRadius='4' Background='#FF334155' Margin='1,0'/></ControlTemplate></Thumb.Template></Thumb></Track.Thumb></Track></Grid>
      </ControlTemplate></Setter.Value></Setter>
    </Style>
  </Window.Resources>

  <Border Margin='8' CornerRadius='16' Background='#FF101622' BorderBrush='#FF263248' BorderThickness='1'>
    <Border.Effect><DropShadowEffect BlurRadius='26' ShadowDepth='0' Opacity='0.5' Color='#000000'/></Border.Effect>
    <Grid>
      <Grid.RowDefinitions>
        <RowDefinition Height='54'/><RowDefinition Height='Auto'/><RowDefinition Height='Auto'/><RowDefinition Height='*'/><RowDefinition Height='Auto'/><RowDefinition Height='Auto'/>
      </Grid.RowDefinitions>

      <Border x:Name='TitleBar' Grid.Row='0' Background='#FF141C2A' CornerRadius='16,16,0,0' BorderBrush='#FF222E42' BorderThickness='0,0,0,1'>
        <Grid Margin='20,0,12,0'>
          <StackPanel Orientation='Horizontal' VerticalAlignment='Center'>
            <Border Width='30' Height='30' CornerRadius='9'>
              <Border.Background><LinearGradientBrush StartPoint='0,0' EndPoint='1,1'><GradientStop Color='#FF3B82F6' Offset='0'/><GradientStop Color='#FF8B5CF6' Offset='1'/></LinearGradientBrush></Border.Background>
              <Path Data='M11,4 L5,15 L11,15 L10,24 L19,11 L13,11 Z' Fill='White' Width='20' Height='20' Stretch='Uniform'/>
            </Border>
            <TextBlock Text='Agent 休眠舱' FontSize='16' FontWeight='Bold' Foreground='#FFF8FAFC' Margin='11,0,0,0' VerticalAlignment='Center'/>
            <Border Background='#FF1E2C45' CornerRadius='6' Padding='7,2' Margin='10,0,0,0' VerticalAlignment='Center'><TextBlock Text='EX版 · 自动托管 · 激活即放' FontSize='11' Foreground='#FF7CB3FF'/></Border>
          </StackPanel>
          <StackPanel Orientation='Horizontal' HorizontalAlignment='Right' VerticalAlignment='Center'>
            <Button x:Name='BtnAllWake' Style='{StaticResource BtnTiny}' Content='全部放出' Height='30' Margin='0,0,10,0' ToolTip='立即解除所有限制并唤醒全部'/>
            <Button x:Name='BtnMin' Style='{StaticResource WinBtn}' Content='—' ToolTip='最小化到托盘'/>
            <Button x:Name='BtnClose' Style='{StaticResource WinBtn}' Content='✕' Margin='4,0,0,0' ToolTip='收起到右下角托盘继续托管（退出请点底部「退出并恢复全部」）'/>
          </StackPanel>
        </Grid>
      </Border>

      <!-- Global auto-host bar -->
      <Border Grid.Row='1' Background='#FF14243A' BorderBrush='#FF1E3A5F' BorderThickness='1' CornerRadius='12' Padding='16,10' Margin='20,12,20,8'>
        <Grid>
          <StackPanel Orientation='Horizontal' VerticalAlignment='Center'>
            <CheckBox x:Name='SwGlobalAuto' Style='{StaticResource Sw}' Content='全局自动托管' IsChecked='True' FontSize='14' FontWeight='Bold'/>
            <TextBlock Text='超过设定时间闲置自动进入温和效率模式 · 切回窗口或检测到任务负载立即恢复满速' FontSize='12' Foreground='#FF7CB3FF' VerticalAlignment='Center' Margin='14,0,0,0'/>
          </StackPanel>
          <CheckBox x:Name='SwAutoStart' Style='{StaticResource Sw}' Content='开机自动后台运行' HorizontalAlignment='Right' VerticalAlignment='Center' FontSize='12'/>
        </Grid>
      </Border>

      <!-- KPI -->
      <Grid Grid.Row='2' Margin='20,4,20,10'>
        <Grid.ColumnDefinitions><ColumnDefinition Width='*'/><ColumnDefinition Width='*'/><ColumnDefinition Width='*'/><ColumnDefinition Width='*'/></Grid.ColumnDefinitions>
        <Border Grid.Column='0' Background='#FF182130' BorderBrush='#FF26334A' BorderThickness='1' CornerRadius='12' Padding='15,11' Margin='0,0,6,0'>
          <StackPanel><TextBlock Text='受监控 Agent 总内存' FontSize='12' Foreground='#FF94A3B8'/><TextBlock x:Name='TxtTotalRam' Text='-- GB' FontSize='23' FontWeight='Bold' Foreground='#FFF1F5F9' Margin='0,3,0,2'/><TextBlock x:Name='TxtTotalRamSub' Text='统计中...' FontSize='11' Foreground='#FF64748B'/></StackPanel>
        </Border>
        <Border Grid.Column='1' Background='#FF182130' BorderBrush='#FF26334A' BorderThickness='1' CornerRadius='12' Padding='15,11' Margin='6,0'>
          <StackPanel><TextBlock Text='当前已节能 / 休眠' FontSize='12' Foreground='#FF94A3B8'/><TextBlock x:Name='TxtLimited' Text='0 项' FontSize='23' FontWeight='Bold' Foreground='#FF38BDF8' Margin='0,3,0,2'/><TextBlock x:Name='TxtLimitedSub' Text='全速运行中' FontSize='11' Foreground='#FF64748B'/></StackPanel>
        </Border>
        <Border Grid.Column='2' Background='#FF182130' BorderBrush='#FF26334A' BorderThickness='1' CornerRadius='12' Padding='15,11' Margin='6,0'>
          <StackPanel><TextBlock Text='纳入托管范围' FontSize='12' Foreground='#FF94A3B8'/><TextBlock x:Name='TxtManaged' Text='--' FontSize='23' FontWeight='Bold' Foreground='#FFA78BFA' Margin='0,3,0,2'/><TextBlock x:Name='TxtManagedSub' Text='自动托管已开启' FontSize='11' Foreground='#FF64748B'/></StackPanel>
        </Border>
        <Border Grid.Column='3' Background='#FF182130' BorderBrush='#FF26334A' BorderThickness='1' CornerRadius='12' Padding='15,11' Margin='6,0,0,0'>
          <StackPanel><TextBlock Text='本机实时负载' FontSize='12' Foreground='#FF94A3B8'/><TextBlock x:Name='TxtSysCpu' Text='CPU --%' FontSize='23' FontWeight='Bold' Foreground='#FF34D399' Margin='0,3,0,2'/><TextBlock x:Name='TxtSysMem' Text='可用内存 -- GB' FontSize='11' Foreground='#FF64748B'/></StackPanel>
        </Border>
      </Grid>

      <!-- Tabs -->
      <TabControl Grid.Row='3' Background='Transparent' BorderThickness='0' Margin='20,0,20,4'>
        <TabItem Style='{StaticResource DarkTab}' IsSelected='True'>
          <TabItem.Header>Agent 家族</TabItem.Header>
          <Grid Margin='0,4,0,0'>
            <Grid.RowDefinitions><RowDefinition Height='Auto'/><RowDefinition Height='*'/></Grid.RowDefinitions>
            <Grid Grid.Row='0' Margin='0,0,0,8'>
              <StackPanel Orientation='Horizontal'>
                <Button x:Name='BtnQos' Style='{StaticResource BtnTeal}' Content='温和效率' Margin='0,0,8,0' ToolTip='微软 EcoQoS 原生效率模式 + 内存上限，不断网络连接'/>
                <Button x:Name='BtnEco' Style='{StaticResource BtnBlue}' Content='节能限流' Margin='0,0,8,0'/>
                <Button x:Name='BtnFrz' Style='{StaticResource BtnIce}' Content='深度冻结' Margin='0,0,8,0'/>
                <Button x:Name='BtnWake' Style='{StaticResource BtnGreen}' Content='立即放出' Margin='0,0,8,0'/>
              </StackPanel>
              <StackPanel Orientation='Horizontal' HorizontalAlignment='Right' VerticalAlignment='Center'>
                <TextBlock Text='已选 ' FontSize='12' Foreground='#FF64748B' VerticalAlignment='Center'/><TextBlock x:Name='TxtSelCount' Text='0' FontSize='12' FontWeight='Bold' Foreground='#FF60A5FA' VerticalAlignment='Center'/>
                <TextBlock Text=' 家' FontSize='12' Foreground='#FF64748B' VerticalAlignment='Center' Margin='0,0,10,0'/>
                <Button x:Name='BtnSelAll' Style='{StaticResource BtnTiny}' Content='全选' Margin='0,0,5,0'/><Button x:Name='BtnSelNone' Style='{StaticResource BtnTiny}' Content='清空'/>
              </StackPanel>
            </Grid>
            <ScrollViewer Grid.Row='1' VerticalScrollBarVisibility='Auto' HorizontalScrollBarVisibility='Disabled'>
              <StackPanel x:Name='FamPanel'/>
            </ScrollViewer>
          </Grid>
        </TabItem>
        <TabItem Style='{StaticResource DarkTab}'>
          <TabItem.Header>WorkBuddy 子进程释放</TabItem.Header>
          <Grid Margin='0,4,0,0'>
            <Grid.RowDefinitions><RowDefinition Height='Auto'/><RowDefinition Height='Auto'/><RowDefinition Height='*'/></Grid.RowDefinitions>
            <Border Grid.Row='0' Background='#FF17232F' BorderBrush='#FF234055' BorderThickness='1' CornerRadius='12' Padding='14,10' Margin='0,0,0,8'>
              <StackPanel>
                <TextBlock Text='WorkBuddy 的所有对话共用一个界面渲染进程（不能单独冻结某一个对话窗口，否则会卡死整个 WorkBuddy）；但它为不同会话派生了多批独立 MCP/沙箱子进程。' FontSize='12' Foreground='#FFCBD5E1' TextWrapping='Wrap' LineHeight='19'/>
                <TextBlock x:Name='TxtBatchSummary' Text='正在读取子进程批次...' FontSize='12' Foreground='#FF38BDF8' Margin='0,6,0,0' TextWrapping='Wrap'/>
                <TextBlock Text='策略：闲置批次自动温和限制（不冻结网络、请求到来有 CPU 活动时立即恢复满速）。单击右键卡片可单独立即放出该批次。' FontSize='11' Foreground='#FF64748B' Margin='0,5,0,0' TextWrapping='Wrap'/>
              </StackPanel>
            </Border>
            <StackPanel Grid.Row='1' Orientation='Horizontal' Margin='0,0,0,10'>
              <Button x:Name='BtnHostIdleBatches' Style='{StaticResource BtnTeal}' Content='立即托管当前空闲批次' Margin='0,0,8,0'/>
              <Button x:Name='BtnWakeAllBatches' Style='{StaticResource BtnGreen}' Content='全部批次恢复满速'/>
            </StackPanel>
            <ScrollViewer Grid.Row='2' VerticalScrollBarVisibility='Auto' HorizontalScrollBarVisibility='Disabled'>
              <StackPanel x:Name='BatchPanel'/>
            </ScrollViewer>
          </Grid>
        </TabItem>
      </TabControl>

      <!-- Settings -->
      <Border Grid.Row='4' Background='#FF182130' BorderBrush='#FF26334A' BorderThickness='1' CornerRadius='14' Padding='18,11' Margin='20,2,20,8'>
        <StackPanel>
          <Grid>
            <Grid.ColumnDefinitions><ColumnDefinition Width='*'/><ColumnDefinition Width='22'/><ColumnDefinition Width='*'/><ColumnDefinition Width='22'/><ColumnDefinition Width='*'/></Grid.ColumnDefinitions>
            <StackPanel Grid.Column='0'>
              <Grid><TextBlock Text='节能时 CPU 软配额' FontSize='12' Foreground='#FF94A3B8'/><TextBlock x:Name='TxtCpuVal' Text='3%' FontSize='13' FontWeight='Bold' Foreground='#FF60A5FA' HorizontalAlignment='Right'/></Grid>
              <Slider x:Name='SliderCpu' Style='{StaticResource Sl}' Minimum='1' Maximum='30' Value='3'/>
            </StackPanel>
            <StackPanel Grid.Column='2'>
              <Grid><TextBlock Text='单进程内存上限' FontSize='12' Foreground='#FF94A3B8'/><TextBlock x:Name='TxtMemVal' Text='256 MB' FontSize='13' FontWeight='Bold' Foreground='#FF38BDF8' HorizontalAlignment='Right'/></Grid>
              <Slider x:Name='SliderMem' Style='{StaticResource Sl}' Minimum='64' Maximum='1024' Value='256'/>
            </StackPanel>
            <StackPanel Grid.Column='4'>
              <Grid><TextBlock Text='自动托管超时时间' FontSize='12' Foreground='#FF94A3B8'/><TextBlock x:Name='TxtMinVal' Text='3 分钟' FontSize='13' FontWeight='Bold' Foreground='#FFA78BFA' HorizontalAlignment='Right'/></Grid>
              <Slider x:Name='SliderMin' Style='{StaticResource Sl}' Minimum='1' Maximum='60' Value='3'/>
            </StackPanel>
          </Grid>
          <Grid Margin='0,9,0,0'>
            <StackPanel Orientation='Horizontal'>
              <CheckBox x:Name='SwAutoWake' Style='{StaticResource Sw}' Content='切到前台自动放出' IsChecked='True' FontSize='12' Margin='0,0,22,0'/>
              <CheckBox x:Name='SwAutoBusy' Style='{StaticResource Sw}' Content='检测到任务负载自动提速' IsChecked='True' FontSize='12'/>
            </StackPanel>
            <Button x:Name='BtnExitAll' Style='{StaticResource BtnRedGhost}' Content='退出并恢复全部' HorizontalAlignment='Right' Height='32' FontSize='12'/>
          </Grid>
        </StackPanel>
      </Border>

      <!-- Log -->
      <Border Grid.Row='5' Background='#FF0B101A' BorderBrush='#FF1F2A3D' BorderThickness='1' CornerRadius='12' Padding='14,8' Margin='20,0,20,15' Height='104'>
        <Grid><Grid.RowDefinitions><RowDefinition Height='Auto'/><RowDefinition Height='*'/></Grid.RowDefinitions>
          <TextBlock Grid.Row='0' Text='运行日志' FontSize='11' FontWeight='SemiBold' Foreground='#FF94A3B8' Margin='0,0,0,3'/>
          <TextBox x:Name='LogBox' Grid.Row='1' Background='Transparent' BorderThickness='0' Foreground='#FF7D8CA3' FontFamily='Cascadia Mono, Consolas, Microsoft YaHei UI' FontSize='12' IsReadOnly='True' TextWrapping='Wrap' VerticalScrollBarVisibility='Auto' AcceptsReturn='True'/>
        </Grid>
      </Border>

      <Thumb x:Name='ResizeThumb' Grid.Row='5' Width='18' Height='18' HorizontalAlignment='Right' VerticalAlignment='Bottom' Cursor='SizeNWSE' Margin='0,0,10,8' Opacity='0.5'>
        <Thumb.Template><ControlTemplate TargetType='Thumb'><Path Data='M2,14 L14,2 M8,14 L14,8 M14,14 L14,14' Stroke='#FF64748B' StrokeThickness='1.5'/></ControlTemplate></Thumb.Template>
      </Thumb>
    </Grid>
  </Border>
</Window>";
        }
    }
}