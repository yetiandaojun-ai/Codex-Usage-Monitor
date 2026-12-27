using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using Microsoft.Win32;
using System.Windows.Documents;
using System.IO;
using System.Globalization;
using System.Linq;
namespace UsageDesk;
public partial class Dashboard
{
    void SaveCard()
    {
        if (!ready || exportList.Count == 0)
        {
            Notify(T("没有可分享的记录", "No usage to share"));
            return;
        }
        var ticket = PrepareExport();
        if (ticket == null)
            return;
        byte[] snapshot;
        try
        {
            snapshot = EncodeCard();
        }
        catch { Notify(T("用量图生成失败", "Could not create the usage image")); return; }
        var file = new SaveFileDialog { Title = T("保存匿名用量图", "Save anonymous usage image"), Filter = T("PNG 图片|*.png", "PNG image|*.png"), FileName = T("Codex用量-", "CodexUsage-") + DateTime.Now.ToString("yyyyMMdd-HHmmss", US) };
        if (file.ShowDialog(this) != true || !ConfirmExport(ticket))
            return;
        try
        {
            File.WriteAllBytes(file.FileName, snapshot);
            Notify(T("已保存匿名用量图", "Anonymous usage image saved"));
        }
        catch (Exception e) { MessageBox.Show(this, T("保存失败。", "Save failed. ") + e.Message, T("Codex 用量助手", "Codex Usage Monitor")); }
    }
    void DrawCard(string path) => File.WriteAllBytes(path, EncodeCard());
    byte[] EncodeCard()
    {
        var x = Totals.Sum(exportList, tariff, Now, 0);
        string title = page == 5 ? DailyCaption : AccountCalendar ? T("Codex  ·  账号用量", "Codex  ·  Account usage") :
            "Codex  ·  " + (viewing?.Title ?? T("用量统计", "Usage"));
        string stamp = page == 5 ?
          (daySelected?.ToString("yyyy-MM-dd", US) ?? DateTime.Today.AddDays(1 - days).ToString("yyyy-MM-dd", US) + T(" 至 ", " to ") + DateTime.Today.ToString("MM-dd", US)) :
          ((AccountCalendar ? from : Math.Max(viewing?.Start ?? from, from)).Local().ToString("yyyy/MM/dd HH:mm", US) + "  —  " + (to - 1).Local().ToString("MM/dd HH:mm", US));
        stamp += ScopeNote;
        string right = page == 5 || viewing == null || AccountCalendar ? T("本机使用统计", "Local activity") :
            T((picked == null ? "当前" : "末次记录") + viewing.Period + "已用 " + viewing.Used.ToString("0.#") + "%",
                picked == null ? $"{viewing.Period} · {viewing.Used:0.#}% used" : $"Last snapshot · {viewing.Used:0.#}% used");
        var top = new Grid();
        string equivalent = x.Calls > 0 && x.Calls == x.Unpriced ? T("暂无可用费率", "No applicable rates") :
            T("API 等值 ", "API equivalent ") + Converted(x);
        top.Children.Add(new BannerSurface(Dark));
        top.Children.Add(Pad(Stack(
            Col("* a", Row(Icon("pulse", "#89F7DB", 23), Pad(Txt(title, 17, W, true), 10)), Txt(right, 14, "#EBEAFF", true)),
            Pad(Txt(stamp, 13, "#E3E2FE"), 0, 10),
            Pad(Col("* a", Txt(Num(x.All) + T(" Token", " tokens"), 35, W, true), End(Txt(Cash(x), 33, W, true))), 0, 22),
            Pad(Col("* a", Txt(N(x.Calls) + T(" 次请求    ·    缓存命中率 ", x.Calls == 1 ? " request    ·    Hit rate " : " requests    ·    Hit rate ") + Pct(x.Hit), 14, "#EDF0FF"), End(Txt(equivalent, 14, W))), 0, 6)), 24, 23, 24, 23));
        var body = Stack(top);
        var table = Stack();
        var h = Col("* 1.2* 1*", Txt(T("用量明细", "Breakdown"), 14, Sub, true), End(Txt(T("Token 数", "Tokens"), 14, Sub)), End(Txt(T("API 等值 / USD", "API value (USD)"), 14, Sub)));
        table.Children.Add(Pad(h, 0, 3, 0, 10));
        void Add(string label, long amount, decimal cost, string color, bool total = false)
        {
            table.Children.Add(Divider());
            var line = Col("* 1.2* *", Row(Dot(color, 8), Pad(Txt(label, 15, Ink, total), 10)), End(Txt(N(amount), 16, Ink, true)), End(Txt(Partial(x, cost), 16, Ink, total)));
            table.Children.Add(Pad(line, 0, 11, 0, 11));
        }
        Add(T("缓存输入", "Cached input"), x.Cache, x.CacheUSD, Blue);
        Add(T("非缓存输入", "Uncached input"), x.Input - x.Cache, x.InUSD, Sea);
        Add(T("输出（含推理）", "Output incl. reasoning"), x.Output, x.OutUSD, Gold);
        Add(T("合计", "Total"), x.All, x.Cash, Purple, true);
        body.Children.Add(Pad(PanelCard(table, 22), 0, 16));
        body.Children.Add(Pad(Col("* a", Txt(T("扣除缓存后  ", "Net  ") + N(x.Net) + T(" Token", " tokens"), 14, Ink, true), Txt(T("推理输出  ", "Reasoning  ") + N(x.Reason), 14, Sub)), 3, 16, 3));
        var footnote = Txt((x.Unpriced > 0 ? x.Unpriced + T(" 笔未定价  ·  ", " unpriced  ·  ") : "") +
            T("仅含本机记录，等值费用不代表实际扣款", "Local records only. Costs are estimates."), 12, Sub);
        footnote.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(Pad(Col("* a", Pad(footnote, 0, 0, 8), Txt(DateTime.Now.ToString("yyyy-MM-dd HH:mm", US), 12, Sub)), 3, 10, 3));
        var card = Box(body, Bg, 0, 22);
        int width = (int)Math.Ceiling((English ? 792 : 680) * Math.Max(1, UiStyle.TextScale));
        card.Width = width;
        card.SetValue(TextElement.FontFamilyProperty, UiStyle.Font);
        card.Measure(new Size(width, double.PositiveInfinity));
        int height = (int)Math.Ceiling(card.DesiredSize.Height);
        card.Arrange(new Rect(0, 0, width, height));
        card.UpdateLayout();
        var bmp = new RenderTargetBitmap(width * 2, height * 2, 192, 192, PixelFormats.Pbgra32);
        bmp.Render(card);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bmp));
        using var output = new MemoryStream();
        png.Save(output);
        return output.ToArray();
    }
}
