using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Controls;
using SkiaSharp;
using VRCX.Desktop.Models;

namespace VRCX.Desktop.Views.Pages;

public partial class TimeGalleryView
{
    private void Range(DateTime start, DateTime end)
    {
        if (end < start) { Status.Text = "结束日期不能早于开始日期"; return; }
        (_from,_until) = (start.Date,end.Date);
        Draw();
    }

    private Control ReportPage()
    {
        var monday = _day.AddDays(-(((int)_day.DayOfWeek+6)%7));
        var start = new CalendarDatePicker { SelectedDate = _from };
        var end = new CalendarDatePicker { SelectedDate = _until };
        var anon = new CheckBox { Content = "隐藏昵称、世界名称和照片", IsChecked = _anonymous };
        anon.IsCheckedChanged += (_,_) => _anonymous = anon.IsChecked == true;
        var report = new GalleryReport(_data,_marks,_friends,_from,_until,Scope);
        var config = Card(Text("报告周期",16),Row(Btn("周报",() => Range(monday,monday.AddDays(6))),
            Btn("月报",() => Range(_month,_month.AddMonths(1).AddDays(-1))),
            Btn("年报",() => Range(new(_day.Year,1,1),new(_day.Year,12,31)))),
            Hint("开始日期"),start,Hint("结束日期"),end,Btn("生成自定义报告",() =>
            {
                if (start.SelectedDate is { } a && end.SelectedDate is { } b) Range(a,b);
                else Status.Text = "请选择完整日期";
            }),Text("导出到本机",16),anon,
            Hint("关闭后将包含真实昵称、世界名称和最多六张非私密照片。私人回忆不会导出。"),
            Row(Btn("长图",() => Export(report,"png"),true),Btn("PDF",() => Export(report,"pdf")),Btn("HTML",() => Export(report,"html"))));
        var detail = Stack(Text(report.Title,22),Hint(report.Range));
        foreach (var line in report.Summary) detail.Children.Add(Text(line,14));
        if (report.Activity.Length > 0)
        {
            detail.Children.Add(Text("行程分布",16));
            int max = report.Activity.Max(a => a.Count);
            var activity = Stack();
            foreach (var (label,count) in report.Activity)
                activity.Children.Add(Row(Hint(label), new ProgressBar { Value = count, Maximum = max, Width = 165, Height = 9 }, Hint(count + " 次")));
            detail.Children.Add(new ScrollViewer { Content = activity, MaxHeight = 150 });
        }
        detail.Children.Add(Text("常去世界与同行好友",16));
        foreach (var line in report.Lines(false).Skip(report.Summary.Length)) detail.Children.Add(Text(line));
        detail.Children.Add(Tiles(report.Pictures(false)));
        return Columns(config,Card(detail));
    }

    private void Export(GalleryReport report, string extension) => _ = Run(async ct =>
    {
        bool anonymous = _anonymous;
        var file = await Pick($"时光报告-{_from:yyyyMMdd}-{_until:yyyyMMdd}",extension,ct);
        if (file == null || !await Verify(ct)) return;
        var pictures = new List<byte[]>();
        foreach (var p in report.Pictures(anonymous))
        {
            Check(ct);
            pictures.Add(await _vm!.Cloud.GalleryMediaAsync(_cfg,p.Id,ct));
        }
        var bytes = await Task.Run(() => RenderReport(report,anonymous,extension,pictures),ct);
        Check(ct);
        await Write(file,bytes,ct);
    });

    internal static byte[] RenderReport(GalleryReport report, bool anonymous, string extension, List<byte[]> pictures)
    {
        string[] lines = report.Lines(anonymous);
        using var output = new MemoryStream();
        int count = anonymous ? 0 : pictures.Count;
        int height = 225 + lines.Length*48 + ((count+1)/2)*260;
        using var font = SKTypeface.FromFamilyName("Microsoft YaHei");
        using var ink = new SKPaint { Typeface = font, TextSize = 26, IsAntialias = true, Color = SKColor.Parse("#263D52") };
        void Paint(SKCanvas canvas)
        {
            canvas.Clear(SKColor.Parse("#F2F6FA"));
            using var head = new SKPaint { Typeface = font, TextSize = 48, IsAntialias = true, Color = SKColor.Parse("#176C79") };
            canvas.DrawText(report.Title,58,80,head);
            canvas.DrawText(report.Range,58,136,ink);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].ReplaceLineEndings(" ");
                if (ink.MeasureText(line) > 835) line = line[..(int)ink.BreakText(line,790)] + "…";
                canvas.DrawText(line,58,200+i*48,ink);
            }
            for (int i = 0; i < count; i++)
            {
                ValidatePicture(pictures[i]);
                using var bitmap = SKBitmap.Decode(pictures[i]) ?? throw new InvalidDataException();
                float scale = Math.Min(406f/bitmap.Width,236f/bitmap.Height);
                canvas.DrawBitmap(bitmap,SKRect.Create(58+(i%2)*425,215+lines.Length*48+i/2*260,
                    bitmap.Width*scale,bitmap.Height*scale));
            }
        }
        using var surface = SKSurface.Create(new SKImageInfo(950,height));
        Paint(surface.Canvas);
        using var image = surface.Snapshot();
        if (extension == "pdf")
        {
            // Avoid embedding the full platform CJK font in each local report.
            using var doc = SKDocument.CreatePdf(output);
            doc.BeginPage(950,height).DrawImage(image,0,0);
            doc.EndPage();
            doc.Close();
            return output.ToArray();
        }
        using var png = image.Encode(SKEncodedImageFormat.Png,100);
        if (extension == "png") return png.ToArray();
        var text = string.Join("",lines.Select(line => "<p>" + WebUtility.HtmlEncode(line) + "</p>"));
        return Encoding.UTF8.GetBytes("<!doctype html><html lang=\"zh-CN\"><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">" +
            "<title>时光报告</title><body style=\"max-width:860px;margin:auto;font:16px sans-serif;color:#263D52\">" +
            $"<details><summary>查看文字统计 · {report.Range}</summary>{text}</details>" +
            $"<img alt=\"时光报告\" width=\"100%\" src=\"data:image/png;base64,{Convert.ToBase64String(png.ToArray())}\"></body></html>");
    }
}
