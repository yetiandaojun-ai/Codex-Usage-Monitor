using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Linq;

namespace UsageDesk;

public partial class Dashboard
{
    bool profileReady;
    bool RecoverSettings()
    {
        if (IsSample)
            return true;
        while (prefs.SaveBlocked)
        {
            bool restore = false, retry = false;
            var pop = SessionPopup(T("设置读取失败", "Preferences could not be read"));
            var content = Stack(
                Txt(T("已暂停写入，原文件保留", "Writes paused. Your file is intact."), 17, Ink, true),
                Pad(AccountNote(T("设置文件可能正被占用、已损坏，或由更新版本创建。请先关闭其他实例，再重试。恢复备份时也会保留当前文件。", "The file may be in use, invalid or from a newer version. Close other instances and retry. Restoring a backup also preserves the current file.")), 0, 12));
            var buttons = Row(ActionButton(T("退出", "Exit"), () => pop.DialogResult = false));
            if (prefs.CanRestore)
                buttons.Children.Add(Pad(ActionButton(T("恢复上次备份", "Restore backup"), () =>
                {
                    restore = true;
                    pop.DialogResult = true;
                }), 9));
            buttons.Children.Add(Pad(ActionButton(T("重试", "Retry"), () => { retry = true; pop.DialogResult = true; }, "refresh", true), 9));
            content.Children.Add(Pad(End(buttons), 0, 20));
            content.Width = 452;
            pop.Content = Pad(content, 20, 20, 20, 20);
            if (pop.ShowDialog() != true || (!restore && !retry))
                return false;
            if (restore && !prefs.RestorePrevious() && Preferences.Read().SaveBlocked)
                MessageBox.Show(this, T("未能恢复，原文件保持不变。", "Restore failed. The original was preserved."), Title);
            ReloadImportedProfile();
        }
        return true;
    }
    void ReloadImportedProfile()
    {
        if (IsSample)
            return;
        prefs = Preferences.Read();
        if (prefs.SaveBlocked)
            return;
        ConfigureSetup();
        var prices = Tariff.Load();
        tariff = prices with
        {
            UsdCny = InitialRate(prices)
        };
        ratesBad = prices.Warning != null;
        Topmost = prefs.Pinned;
        LoadAppearance();
        appliedEnglish = English;
        MoveInsideWorkArea(prefs.X, prefs.Y, prefs.Width, prefs.Height, false);
        Build();
    }
    bool InitializeProfile()
    {
        if (IsSample)
        {
            profileReady = true;
            return true;
        }
        bool Fail(string reason)
        {
            MessageBox.Show(this, reason, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (!ProfileApproved(prefs) || prefs.SaveBlocked)
            return Fail(T("尚未确认此目录的访问权限。", "Access to this profile has not been confirmed."));
        try
        {
            Directory.CreateDirectory(Paths.Local);
            string ledgerFile = Path.Combine(Paths.Local, "accounts-v1.json");
            bool existing = File.Exists(ledgerFile);
            accounts = AccountLedger.Load(ledgerFile);
            if (!accounts.IsAvailable || !accounts.EnsureStored())
                return Fail(T("账号账本无法安全读取或保存。已停止同步，请检查文件权限或恢复原账本。", "The account ledger is unavailable. Sync stopped. Check permissions or restore the original ledger."));
            bool migrated = existing && prefs.LegacyImported && string.IsNullOrEmpty(prefs.LedgerGeneration);
            if (!prefs.BindLedger(accounts, migrated))
                return Fail(T("无法安全隔离旧历史，已停止写入。", "Unable to isolate old history safely. Writes stopped."));
            archive = MeterArchive.Open(Path.Combine(Paths.Local, "quota-trail-v3.json"), accounts.Generation, migrated, id => accounts.Find(id) != null, accounts.ReserveThrough);
            if (migrated && archive.Failed)
                return Fail(T("无法迁移额度历史，已保留导入标记。请关闭占用文件的程序后重试。", "Could not migrate quota history. The import is still pending. Close other programs using the file and retry."));
            prefs.LegacyImported = false;
            if (!prefs.Save())
                return Fail(T("无法保存当前档案，已停止写入，请检查权限。", "Cannot save this profile. Check permissions."));
            profileReady = true;
            if (prefs.HistoryIsolated || archive.Isolated)
                MessageBox.Show(this, T("部分旧记录无法确认归属。原文件已另存为 .isolated 备份，这些记录不会关联到其他账号。", "Some records could not be matched to an account. The originals have been kept in .isolated backups."), Title);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Fail(T("档案不可用，原有记录保留。请检查文件权限。", "Profile unavailable. Check file permissions. Existing records were preserved."));
        }
    }
}
