using System;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace UsageDesk;

sealed partial class Preferences
{
    public bool LocalAccess
    {
        get; set;
    }
    public string CodexExecutable { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public bool HistoryOnly { get; set; } = true;
    public bool LegacyImported
    {
        get; set;
    }

    internal void Approve(string id, string executable)
    {
        ProfileId = id;
        LocalAccess = true;
        HistoryOnly = string.IsNullOrEmpty(executable);
        CodexExecutable = executable;
    }

    internal bool ApprovedFor(string id) => LocalAccess && !string.IsNullOrEmpty(id) && ProfileId == id;
}

public partial class Dashboard
{
    internal static bool ProfileApproved(Preferences p)
    {
        if (!Paths.LocalEnabled || p.SaveBlocked)
            return false;
        try
        {
            return p.ApprovedFor(Paths.ProfileId);
        }
        catch (InvalidDataException) { return false; }
    }

    bool HistoryOnly => !IsSample && (prefs.HistoryOnly || !prefs.LocalAccess);

    void ConfigureSetup()
    {
        if (IsSample)
            return;
        if (!ProfileApproved(prefs))
        {
            prefs.LocalAccess = prefs.ShowTitles = false;
            prefs.HistoryOnly = true;
            prefs.CodexExecutable = "";
        }
        CliLocator.Selected = HistoryOnly ? "" : prefs.CodexExecutable;
    }

    bool ShowWelcomeIfNeeded()
    {
        if (IsSample)
            return true;
        if (ProfileApproved(prefs))
            return HistoryOnly || CliLocator.IsExecutable(CliLocator.Selected) || RunSetup(false);
        return RunSetup(true);
    }

    void OpenSetup()
    {
        if (IsSample)
        {
            if (preview == null)
                LaunchLiveFromDemo();
            return;
        }
        if (!prefs.LocalAccess)
            return;
        if (RunSetup(false))
            Manual();
    }

    enum SetupChoice
    {
        Cancel, Local, Demo
    }

    bool RunSetup(bool welcome)
    {
        string Caption() => welcome ? T("欢迎使用 Codex 用量助手", "Welcome to Codex Usage Monitor") : T("连接设置", "Connection settings");
        var dialog = SessionPopup(Caption());
        var originalEnglish = English;
        var chosen = SetupChoice.Cancel;
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = Math.Max(260, SystemParameters.WorkArea.Height - 86)
        };
        void Finish(SetupChoice choice)
        {
            chosen = choice;
            dialog.DialogResult = choice != SetupChoice.Cancel;
        }
        void Refresh(string path)
        {
            dialog.Title = Caption();
            scroll.Content = BuildSetup(welcome, Finish, Refresh, path);
            scroll.ScrollToTop();
        }
        dialog.Content = scroll;
        Refresh(prefs.CodexExecutable ?? "");
        dialog.ShowDialog();
        if (originalEnglish != English && chosen == SetupChoice.Local)
            SetLanguage(English ? "en-US" : "zh-CN", true);
        if (chosen == SetupChoice.Demo)
            LaunchDemo();
        return chosen == SetupChoice.Local;
    }

    // A preview only renders example values. It never probes the host's CLI or profile.
    FrameworkElement SetupContent(Action close) => BuildSetup(true, _ => close());

    FrameworkElement BuildSetup(bool welcome, Action<SetupChoice> finish, Action<string>? refresh = null, string? priorPath = null)
    {
        var selected = IsSample ? "" : priorPath ?? prefs.CodexExecutable ?? "";
        string? candidate = null;
        var head = Row(Mark(), Pad(Stack(
            Txt(welcome ? T("欢迎使用 Codex 用量助手", "Welcome to Codex Usage Monitor") : T("连接设置", "Connection settings"), 18, Ink, true),
            Pad(Txt(T("独立开源工具  ·  非 OpenAI 官方应用", "Independent open-source app · Unaffiliated with OpenAI"), 12, Sub), 0, 3)), 11));
        var content = Stack(head);
        if (welcome)
        {
            var language = Switcher(new[] { "简体中文", "English" }, English ? 1 : 0, index =>
            {
                if (refresh == null || English == (index == 1))
                    return;
                SetLanguage(index == 1 ? "en-US" : "zh-CN", false);
                refresh(selected);
            }, true);
            AutomationProperties.SetName(language, "Language / 语言");
            content.Children.Add(Pad(Col("* a", Txt("Language / 语言", 13, Sub, true), language), 0, 17));
        }
        content.Children.Add(Pad(AccountNote(welcome
            ? T("可先用模拟数据体验，或连接已登录的 Codex，查看本机用量和账号额度。", "Try the demo, or connect to your signed-in Codex client to see local usage and account limits.")
            : T("保存后立即重新同步。如暂时无法获取额度，请先在 Codex 中完成登录。", "Saving starts a new sync. If quota data is unavailable, sign in to Codex first.")), 0, 14, 0, 15));

        var label = Txt("", 12.5, Sub, true);
        var dot = Dot(Dim);
        TextBox ReadablePath(string name)
        {
            var field = new TextBox
            {
                IsReadOnly = true,
                IsTabStop = true,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 4,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Foreground = B(Ink),
                Background = B(Light),
                FontSize = 12 * FontScale,
                BorderThickness = new Thickness(0),
                IsReadOnlyCaretVisible = true
            };
            AutomationProperties.SetName(field, name);
            return field;
        }
        var fileText = ReadablePath(T("Codex 程序位置", "Codex executable path"));
        var pathBox = Box(fileText, Light, 7, 10);
        CheckBox? import = null;
        Button accept = null!;
        accept = ActionButton(T("连接并同步", "Connect and sync"), () => Connect(false), "check", true);
        var history = ActionButton(T("仅查看本机历史", "Local history only"), () => Connect(true), "clock");
        var automatic = ActionButton(T("自动检测", "Auto-detect"), () => { selected = ""; Detect(); }, "refresh");
        var browse = ActionButton(T("选择程序", "Browse"), Browse, "search");
        void Detect()
        {
            bool explicitPath = !string.IsNullOrEmpty(selected);
            candidate = IsSample ? "codex.exe" : CliLocator.Detect(selected);
            bool found = candidate != null;
            dot.Fill = B(found ? Sea : Gold);
            label.Text = found ? candidate == CliLocator.Selected && !IsSample ? T("已确认", "Approved") : T("待确认", "Pending approval") :
                explicitPath ? T("路径失效，请重新选择", "Unavailable. Select again.") : T("未找到程序", "Not found");
            label.Foreground = B(found ? Teal : Warm);
            fileText.Text = IsSample ? @"C:\Example\Codex\codex.exe" :
                candidate ?? (explicitPath ? selected : T("可手动选择可信的 codex.exe，或仅查看历史记录。", "Select a trusted codex.exe or view local history only."));
            fileText.ToolTip = fileText.Text;
            accept.IsEnabled = found;
        }

        void Browse()
        {
            if (IsSample)
                return;
            var owner = Window.GetWindow(content);
            var picker = new OpenFileDialog
            {
                Title = T("选择已安装且可信的 Codex 程序", "Choose a trusted Codex installation"),
                Filter = T("Codex 程序 (codex.exe)|codex.exe", "Codex executable (codex.exe)|codex.exe"),
                FileName = "codex.exe",
                Multiselect = false,
                CheckFileExists = true,
                RestoreDirectory = true
            };
            if (picker.ShowDialog(owner) != true)
                return;
            if (!CliLocator.IsExecutable(picker.FileName))
            {
                MessageBox.Show(owner, T("请选择本机安装目录下的 codex.exe。脚本和网络路径不能作为程序使用。", "Select a local codex.exe. Scripts and network paths are unsupported."),
                    T("请重新选择", "Choose another file"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            selected = Path.GetFullPath(picker.FileName);
            Detect();
        }

        void Connect(bool historyOnly)
        {
            if (IsSample)
            {
                finish(SetupChoice.Cancel);
                return;
            }
            string approved = "";
            if (!historyOnly)
            {
                // Recheck exactly the path visible in the dialog, never rediscover on click.
                approved = candidate ?? "";
                if (!CliLocator.IsExecutable(approved))
                {
                    selected = approved;
                    Detect();
                    return;
                }
                if (!string.Equals(CliLocator.Selected, approved, StringComparison.OrdinalIgnoreCase) &&
                    MessageBox.Show(Window.GetWindow(content),
                        T("助手将运行以下程序查询登录账号和额度。请确认它来自可信的 Codex 安装目录。\n\n", "This program will retrieve account and quota information. Confirm that it belongs to a trusted Codex installation.\n\n") + approved,
                        T("确认程序位置", "Confirm executable path"), MessageBoxButton.OKCancel, MessageBoxImage.Question,
                        MessageBoxResult.Cancel) != MessageBoxResult.OK)
                    return;
            }
            if (import?.IsChecked == true)
            {
                if (!Paths.TryImportLegacy(Paths.LegacyRoot, Paths.ProfileId, approved, prefs.Language))
                {
                    MessageBox.Show(Window.GetWindow(content),
                        T("旧资料不完整、无法验证或目标档案已有内容。未合并资料，旧文件保留。可取消勾选后新建档案。", "Some records could not be verified or the target is not empty. Nothing was merged. Uncheck import to start fresh."),
                        T("无法导入", "Import failed"), MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                ReloadImportedProfile();
                import.IsChecked = false;
                import.IsEnabled = false;
            }
            bool changed = CliLocator.Selected != approved;
            var previous = (prefs.ProfileId, prefs.LocalAccess, prefs.HistoryOnly, prefs.CodexExecutable ?? "");
            prefs.Approve(Paths.ProfileId, approved);
            if (!profileReady && !prefs.Save())
            {
                (prefs.ProfileId, prefs.LocalAccess, prefs.HistoryOnly, prefs.CodexExecutable) = previous;
                MessageBox.Show(Window.GetWindow(content),
                    T("无法保存此目录的访问设置。请检查文件权限后重试。如果配置已被修改，请重启助手。", "Could not save access for this profile. Check permissions and retry. If settings changed, restart the monitor."),
                    T("尚未连接", "Connection pending"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            CliLocator.Selected = approved;
            if (changed && book != null)
                ResetConnectionState();
            if (profileReady && !Save())
                MessageBox.Show(Window.GetWindow(content), T("设置未能写入本机。本次仍可使用，重启后请重新检查设置。", "Settings could not be saved. Check them again after restarting the app."),
                    T("仅本次生效", "This session only"), MessageBoxButton.OK, MessageBoxImage.Information);
            finish(SetupChoice.Local);
        }

        var program = Stack(
            Col("* a", Txt("Codex CLI", 14, Ink, true), Row(dot, Pad(label, 6))),
            Pad(pathBox, 0, 10, 0, 10),
            Row(browse, Pad(automatic, 8)));
        content.Children.Add(PanelCard(program, 15));

        string rootLabel = IsSample ? T("默认目录  ·  .codex", "Default folder  ·  .codex") :
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CODEX_HOME"))
                ? T("默认目录  ·  .codex", "Default folder  ·  .codex") : T("使用 CODEX_HOME", "Using CODEX_HOME");
        var home = Txt(rootLabel, 12, Sub);
        string? logRoot = null;
        string? detailsWarning = null;
        if (!IsSample)
        {
            try
            {
                logRoot = Paths.Home;
                home.ToolTip = logRoot;
            }
            catch (InvalidDataException ex)
            {
                home.Text = T("CODEX_HOME 无效", "Invalid CODEX_HOME");
                home.ToolTip = ex.Message;
                detailsWarning = ex.Message;
            }
        }
        var details = Stack(Col("* a", Txt(T("本机数据", "Local data"), 14, Ink, true), home));
        var rootText = ReadablePath(T("数据根目录", "Data folder"));
        rootText.Text = IsSample ? @"C:\Example\.codex" : logRoot ?? "";
        details.Children.Add(Pad(Box(rootText, Light, 7, 9), 0, 7));
        if (detailsWarning != null)
        {
            details.Children.Add(Pad(AccountNote(detailsWarning + T(" 请修正环境变量后重新打开，或选择进入演示。", " Correct the environment variable and reopen, or try the demo."), Warm), 0, 8));
            accept.IsEnabled = false;
            history.IsEnabled = false;
            automatic.IsEnabled = false;
            browse.IsEnabled = false;
        }
        if (!welcome && logRoot != null)
        {
            var logs = Directory.Exists(Path.Combine(logRoot, "sessions")) ||
                Directory.Exists(Path.Combine(logRoot, "archived_sessions"));
            string dataStatus = logs ? T("已找到会话目录", "Session folder found") : T("未找到会话目录", "Session folder missing");
            string connection = getting ? T("查询中", "Checking") : Active() != null && !fallback ? T("已获取额度", "Quota synced") : T("额度尚未同步", "Quota pending");
            details.Children.Add(Pad(Txt(dataStatus + "   ·   " + connection, 12, Sub), 0, 7));
        }
        details.Children.Add(Pad(AccountNote(T("两种模式均读取上方目录的会话日志并保存统计索引。仅查看历史不会运行 Codex。连接后将运行已确认的程序查询账号和额度，可能联网。", "Both modes read session logs here and save a local index. History only never runs Codex. Connecting runs the approved program and may go online for account and quota data.")), 0, 7));
        if (welcome && !IsSample && logRoot != null && Paths.HasLegacy)
        {
            string title = T("我确认旧资料全部来自上方目录，导入旧档案", "I confirm all old records belong here. Import them.");
            import = new CheckBox { Content = AccountNote(title), Foreground = B(Ink), IsChecked = false };
            AutomationProperties.SetName(import, title);
            details.Children.Add(Pad(import, 0, 10));
            details.Children.Add(Pad(AccountNote(T("旧版未绑定目录。导入账号、任务、轨迹与月报，保留原件。不会继承程序授权、标题、联网汇率或提醒。不确定来源时请勿勾选。", "Older data was not tied to a folder. Import accounts, tasks, readings and months, keeping originals. CLI approval, titles, online rates and alerts stay off. Leave unchecked if unsure."), Warm), 0, 6));
        }
        details.Children.Add(Pad(AccountNote(T("演示模式使用模拟数据，不读取你的账号或会话记录。", "Demo mode uses generated data and never reads your account or sessions.")), 0, 6));
        content.Children.Add(Pad(PanelCard(details, 15), 0, 14));

        var demo = ActionButton(T("进入演示", "Try demo"), () => finish(SetupChoice.Demo), "play");
        var cancel = ButtonEl(Txt(welcome ? T("退出", "Exit") : T("取消", "Cancel"), 12.5, Sub, true),
            () => finish(SetupChoice.Cancel), welcome ? T("退出助手", "Exit app") : T("放弃更改", "Discard changes"), Clear, 7, 7);
        content.Children.Add(Pad(Col("a * a", cancel, new Grid(), demo), 0, 12));
        content.Children.Add(Pad(Col("* a a", new Grid(), history, Pad(accept, 8)), 0, 8));
        content.Width = 456;
        if (detailsWarning == null)
            Detect();
        return Pad(content, 21, 20, 21, 18);
    }

    FrameworkElement EmptyGuide(bool connected)
    {
        bool sample = IsSample;
        bool found = sample || !HistoryOnly && (connected || CliLocator.IsExecutable(CliLocator.Selected));
        bool history = windows.Count > 0;
        var title = sample ? T("暂无演示用量", "No demo activity") :
            HistoryOnly ? T("仅查看本机历史", "Local history only") :
            connected ? T("已连接，当前周期暂无本机用量", "Connected. No local activity this cycle.") :
            !found ? T("未找到 Codex 程序", "Codex not found") : T("暂未同步账号额度", "Account quota unavailable");
        var note = sample ? T("可返回本机模式查看自己的账号。", "Use local mode to view your account.") :
            HistoryOnly ? T("当前不运行 Codex。可在连接设置中确认程序位置并启用额度查询。", "Codex is disabled. Approve an executable in Connection settings to query quota.") :
            connected ? T("完成一次 Codex 请求后，助手会自动更新。若已有使用记录，请检查 CODEX_HOME 是否指向对应的日志目录。", "Usage updates after your next Codex request. If sessions already exist, check that CODEX_HOME points to the correct profile.") :
            !found ? T("请安装并登录 Codex，或在连接设置中指定 codex.exe。你也可以先使用演示模式。", "Install and sign in to Codex, select codex.exe in Connection settings, or try the demo.") :
            T("请确认 Codex 已登录且网络可用，然后重新同步。历史记录可在本地查看。", "Check your sign-in and network connection, then sync again. Saved history is available locally.");
        var actions = new WrapPanel();
        void Add(string name, Action action, string icon, bool strong = false) =>
            actions.Children.Add(Pad(ActionButton(name, action, icon, strong), 0, 0, 8, 6));
        if (sample)
            Add(T("使用本机数据", "Use local data"), OpenSetup, "swap", true);
        else
        {
            if (found)
                Add(T("重新同步", "Sync again"), Manual, "refresh", true);
            Add(T("连接设置", "Connection settings"), OpenSetup, "settings", !found);
            if (history)
                Add(T("周期历史", "Cycle history"), () => Go(3), "clock");
            Add(T("进入演示", "Try demo"), LaunchDemo, "play");
        }
        return PanelCard(Stack(
            Row(Box(Icon(connected ? "check" : "info", connected ? Teal : Purple, 18),
                connected ? Aqua : Tint, 8, 7), Pad(Txt(title, 16, Ink, true), 10)),
            Pad(AccountNote(note), 0, 12, 0, 15), actions), 22);
    }
}
