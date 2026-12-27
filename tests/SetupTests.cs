using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace UsageDesk;

public partial class Dashboard
{
    void CheckWelcomeSetup(Action<string, FrameworkElement> panelShot)
    {
        if (!IsSample || preview == null || Paths.LocalEnabled)
            throw new InvalidOperationException("Welcome checks require an isolated preview.");

        var language = prefs.Language;
        var priorNotice = noticeUntil;
        FrameworkElement view = null!;
        void Refresh(SetupSelection selection) =>
            view = BuildSetup(true, _ => throw new InvalidOperationException("Unexpected setup action."),
                selection, Refresh, sampleLegacy: true);
        CheckBox Import() => (CheckBox)LogicalTreeHelper.FindLogicalNode(view, "LegacyImport");
        void Expect(bool selected, string status) =>
            StateTests.Check(Import().IsChecked == selected && AutomationProperties.GetItemStatus(Import()) == status,
                "welcome import state: " + status);
        void SwitchTo(string caption) => Segments(view).Single(b => (string)b.Content == caption).IsChecked = true;

        try
        {
            SetLanguage("zh-CN", false);
            Refresh(new(""));
            Expect(false, "不导入");
            Import().IsChecked = true;
            Expect(true, "启用本机数据时导入");
            panelShot("-welcome-import", view);
            SwitchTo("English");
            Expect(true, "Import with local data");
            panelShot("-welcome-import-en", view);
            SwitchTo("简体中文");
            Expect(true, "启用本机数据时导入");
            Import().IsChecked = false;
            SwitchTo("English");
            Expect(false, "Skip import");
            Import().IsChecked = true;
            Refresh(new(""));
            Expect(false, "Skip import");
            StateTests.Check(!Paths.LocalEnabled && !prefs.LocalAccess, "welcome preview never requests access");
        }
        finally
        {
            SetLanguage(language, false);
            noticeUntil = priorNotice;
        }
    }
}
