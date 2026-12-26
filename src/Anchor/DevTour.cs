using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Anchor.Core;

namespace Anchor;

/// <summary>
/// Development diagnostics: `Anchor.exe --data-dir &lt;temp&gt; --ui-tour &lt;folder&gt;` seeds an isolated
/// data directory, navigates every dashboard section, renders screenshots and exits. Protection is not
/// started in this mode, so it never blocks or activates anything on the real desktop.
/// </summary>
internal static class UiTour
{
    public static async Task RunAsync(App app, MainWindow main, OverlayWindow overlay, string outDir)
    {
        try
        {
            Directory.CreateDirectory(outDir);
            PrepareTourData(app.Service);
            await Task.Delay(1000);
            Capture((FrameworkElement)main.Content, Path.Combine(outDir, "01-overview.png"));

            foreach (var (section, file) in new[]
                     {
                         ("apps", "02-app-rules.png"),
                         ("sites", "03-site-rules.png"),
                         ("night", "03b-night-lock.png"),
                         ("unlocks", "04-unlock-records.png"),
                         ("settings", "05-settings.png"),
                     })
            {
                main.NavigateForTour(section);
                await Task.Delay(500);
                Capture((FrameworkElement)main.Content, Path.Combine(outDir, file));
                if (section == "settings")
                {
                    var host = main.TicketCountBox.Template.FindName("PART_ContentHost", main.TicketCountBox);
                    AppLog.Write($"tour settings textboxes: [{main.TicketCountBox.Text}] [{main.WaitSecondsBox.Text}] [{main.UnlockMinutesBox.Text}] " +
                                 $"fg={main.TicketCountBox.Foreground} host={host?.GetType().Name ?? "null"}");
                }
            }

            overlay.PrepareOffscreenForTour();
            var decision = app.Service.GetAppDecision("leagueclientux.exe");
            overlay.PopulateForTour(decision);
            await Task.Delay(450);
            Capture((FrameworkElement)overlay.Content, Path.Combine(outDir, "06-overlay-limit.png"));

            overlay.StartUnlockFlowForTour("查一下明天要交的报告里需要的资料。");
            await Task.Delay(1100);
            Capture((FrameworkElement)overlay.Content, Path.Combine(outDir, "07-overlay-unlock.png"));
            overlay.HideOverlay();

            var steam = app.Service.Config.AppRules.FirstOrDefault(r => r.DisplayName == "Steam");
            if (steam is not null)
            {
                var editor = new RuleEditorWindow(isSite: false, existingApp: steam, existingSite: null,
                    existingTargets: Enumerable.Empty<string>())
                {
                    ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -30000, Top = -30000,
                };
                editor.Show();
                await Task.Delay(450);
                Capture((FrameworkElement)editor.Content, Path.Combine(outDir, "08-rule-editor.png"));
                editor.Close();
            }
            AppLog.Write("ui tour completed: " + outDir);
        }
        catch (Exception ex)
        {
            AppLog.Write("ui tour failed: " + ex);
        }
        finally
        {
            app.FinishTour();
        }
    }

    private static void PrepareTourData(AnchorService service)
    {
        service.UpdateConfig(cfg =>
        {
            cfg.UnlockTicketsPerDay = 2;
            cfg.UnlockWaitSeconds = 0;
            cfg.UnlockDurationMinutes = 15;
            foreach (var rule in cfg.AppRules)
            {
                var p = RuleEvaluator.NormalizeProcessName(rule.ProcessName);
                if (p == "steam.exe" || p == "leagueclientux.exe")
                {
                    rule.Enabled = true;
                    rule.DailyLimitMinutes = 30;
                }
            }
            foreach (var rule in cfg.SiteRules)
            {
                var d = RuleEvaluator.NormalizeDomain(rule.Domain);
                if (d == "bilibili.com")
                {
                    rule.Enabled = true;
                    rule.DailyLimitMinutes = 30;
                    rule.BlockedWindows = new List<TimeWindow> { new() { Start = "23:00", End = "07:00" } };
                }
                else if (d == "douyin.com" || d == "youtube.com")
                {
                    rule.Enabled = true;
                    rule.DailyLimitMinutes = 30;
                }
            }
        });

        // Synthetic usage for the screenshots only (23/30 min Steam, 30/30 League, 12/30 Bilibili, …).
        Accumulate(() => service.RecordAppTick("steam.exe", 5), 276);
        Accumulate(() => service.RecordAppTick("leagueclientux.exe", 5), 360);
        Accumulate(() => service.HeartbeatSite("www.bilibili.com", 5), 144);
        Accumulate(() => service.HeartbeatSite("douyin.com", 5), 360);
        Accumulate(() => service.HeartbeatSite("youtube.com", 5), 360);

        // One already-spent ticket so the records view and remaining-ticket counter have content.
        service.StartUnlock("site:bilibili.com");
        service.CompleteUnlockWithoutAi("site:bilibili.com", "查一下教程里讲的那段写法，十分钟后回来。");
        // A visible wait for the unlock-flow screenshot.
        service.UpdateConfig(cfg => cfg.UnlockWaitSeconds = 30);
    }

    private static void Accumulate(Action tick, int count)
    {
        for (var i = 0; i < count; i++) tick();
    }

    private static void Capture(FrameworkElement element, string path)
    {
        element.UpdateLayout();
        var width = element.ActualWidth;
        var height = element.ActualHeight;
        if (width < 50 || height < 50) throw new InvalidOperationException("Nothing to capture for " + Path.GetFileName(path));
        const double scale = 1.5;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
        AppLog.Write($"ui tour captured {Path.GetFileName(path)} ({bitmap.PixelWidth}x{bitmap.PixelHeight})");
    }
}
