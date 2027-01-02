using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Anchor.Core;

namespace Anchor;

/// <summary>
/// Development diagnostics: `Anchor.exe --data-dir &lt;empty-temp&gt; --allow-demo-data --ui-tour &lt;folder&gt;` seeds an isolated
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
            main.ShowPairingForTour();
            await Task.Delay(1000);
            Capture((FrameworkElement)main.Content, Path.Combine(outDir, "01-overview.png"));
            // The overview is taller than the window; capture the usage/category report separately.
            main.ContentScroll.ScrollToVerticalOffset(300);
            await Task.Delay(400);
            Capture((FrameworkElement)main.Content, Path.Combine(outDir, "01b-overview-usage.png"));
            main.ContentScroll.ScrollToVerticalOffset(0);
            await Task.Delay(250);

            foreach (var (section, file) in new[]
                     {
                         ("history", "01c-history.png"),
                         ("apps", "02-app-rules.png"),
                         ("sites", "03-site-rules.png"),
                         ("night", "03b-night-lock.png"),
                         ("unlocks", "04-unlock-records.png"),
                         ("settings", "05-settings.png"),
                         ("review", "01e-review.png"),
                     })
            {
                main.NavigateForTour(section);
                await Task.Delay(500);
                Capture((FrameworkElement)main.Content, Path.Combine(outDir, file));
                if (section == "history")
                {
                    var month = new DateTime(app.Service.Now.Year, app.Service.Now.Month, 1).AddMonths(-1);
                    main.ShowHistoryMonthForTour(month);
                    await Task.Delay(500);
                    Capture((FrameworkElement)main.Content, Path.Combine(outDir, "01d-history-month.png"));
                }
                else if (section == "review")
                {
                    main.ReviewContentPanel.BringIntoView();
                    await Task.Delay(350);
                    var reviewY = main.ReviewContentPanel.TransformToAncestor((Visual)main.Content).Transform(new Point(0, 0)).Y;
                    main.ContentScroll.ScrollToVerticalOffset(main.ContentScroll.VerticalOffset + reviewY - 100);
                    await Task.Delay(400);
                    Capture((FrameworkElement)main.Content, Path.Combine(outDir, "01f-review-content.png"));
                    main.ReviewSuggestionList.BringIntoView();
                    await Task.Delay(300);
                    var suggestionY = main.ReviewSuggestionList.TransformToAncestor((Visual)main.Content).Transform(new Point(0, 0)).Y;
                    main.ContentScroll.ScrollToVerticalOffset(main.ContentScroll.VerticalOffset + suggestionY - 190);
                    await Task.Delay(400);
                    Capture((FrameworkElement)main.Content, Path.Combine(outDir, "01g-review-suggestions.png"));
                    main.ReviewMonthMode.IsChecked = true;
                    await Task.Delay(500);
                    main.ContentScroll.ScrollToTop();
                    await Task.Delay(350);
                    Capture((FrameworkElement)main.Content, Path.Combine(outDir, "01h-review-month.png"));
                }
                if (section == "settings")
                {
                    var host = main.TicketCountBox.Template.FindName("PART_ContentHost", main.TicketCountBox);
                    AppLog.Write($"tour settings textboxes: [{main.TicketCountBox.Text}] [{main.WaitSecondsBox.Text}] [{main.UnlockMinutesBox.Text}] " +
                                 $"fg={main.TicketCountBox.Foreground} host={host?.GetType().Name ?? "null"}");
                    // The usage-category card sits below the first viewport of the settings page; bring it into view.
                    main.UsageCategoriesBox.BringIntoView();
                    await Task.Delay(250);
                    main.ContentScroll.ScrollToVerticalOffset(main.ContentScroll.VerticalOffset + 250);
                    await Task.Delay(400);
                    Capture((FrameworkElement)main.Content, Path.Combine(outDir, "05b-settings-usage-categories.png"));
                    // The per-category manager (rename / delete) sits below the batch text boxes.
                    main.CategoryManagerList.BringIntoView();
                    await Task.Delay(250);
                    var managerY = main.CategoryManagerList.TransformToAncestor((Visual)main.Content).Transform(new Point(0, 0)).Y;
                    main.ContentScroll.ScrollToVerticalOffset(main.ContentScroll.VerticalOffset + managerY - 190);
                    await Task.Delay(400);
                    Capture((FrameworkElement)main.Content, Path.Combine(outDir, "05c-settings-category-manager.png"));
                    // The update card, shown in its conservative "downloaded but unsigned" state (synthetic; no network).
                    var fakeInstaller = Path.Combine(app.Service.RootDir, "updates", "Anchor-Setup-0.13.0.exe");
                    var fakeUpdate = new UpdateInfo
                    {
                        LatestVersion = "0.13.0",
                        HasUpdate = true,
                        ReleaseName = "锚点 Anchor v0.13.0（演示）",
                        ReleaseUrl = UpdateChecker.ReleasesPageUrl,
                        PublishedAt = "2027-01-01T03:00:00Z",
                        Notes = "• 演示用更新说明：版本检查与安全下载。\n• 下载后自动校验 SHA-256，安装前备份本机配置与用量。\n• 安装包未签名或签名无效时不会自动运行。",
                        Installer = new UpdateAsset
                        {
                            Name = "Anchor-Setup-0.13.0.exe",
                            DownloadUrl = "https://github.com/gzb1008/anchor/releases/download/v0.13.0/Anchor-Setup-0.13.0.exe",
                            Size = 56_000_000,
                            Digest = "sha256:" + new string('a', 64),
                        },
                    };
                    main.ShowUpdateForTour(fakeUpdate, fakeInstaller, new string('a', 64));
                    await Task.Delay(300);
                    main.UpdateCurrentText.BringIntoView();
                    await Task.Delay(250);
                    var updateY = main.UpdateCurrentText.TransformToAncestor((Visual)main.Content).Transform(new Point(0, 0)).Y;
                    main.ContentScroll.ScrollToVerticalOffset(main.ContentScroll.VerticalOffset + updateY - 120);
                    await Task.Delay(400);
                    Capture((FrameworkElement)main.Content, Path.Combine(outDir, "05d-settings-update.png"));
                    // The AI summary review switch lives in the AI card below the first viewport.
                    main.AiReviewCheck.BringIntoView();
                    await Task.Delay(250);
                    var aiReviewY = main.AiReviewCheck.TransformToAncestor((Visual)main.Content).Transform(new Point(0, 0)).Y;
                    main.ContentScroll.ScrollToVerticalOffset(main.ContentScroll.VerticalOffset + aiReviewY - 360);
                    await Task.Delay(400);
                    Capture((FrameworkElement)main.Content, Path.Combine(outDir, "05e-settings-ai-review.png"));
                }
                else if (section == "unlocks")
                {
                    // The unlock-record page with the last-7-days scope so the seeded history rows are visible.
                    main.UnlockScope7.IsChecked = true;
                    await Task.Delay(450);
                    Capture((FrameworkElement)main.Content, Path.Combine(outDir, "04b-unlock-history.png"));
                    // Smoke-test the real export writer on the filtered week (temp file, deleted right after).
                    try
                    {
                        var from = app.Service.Now.Date.AddDays(-6);
                        var filtered = UnlockLog.Filter(app.Service.GetUnlockRecords(from, app.Service.Now.Date), "", "all");
                        var exportPath = Path.Combine(app.Service.RootDir, "unlock-export-tour.csv");
                        MainWindow.ExportUnlocksToFile(exportPath, filtered);
                        var bytes = File.ReadAllBytes(exportPath);
                        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
                        AppLog.Write($"tour unlock export rows={filtered.Count} bytes={bytes.Length} bom={hasBom}");
                        File.Delete(exportPath);
                    }
                    catch (Exception ex)
                    {
                        AppLog.Write("tour unlock export failed: " + ex.Message);
                    }
                    // Keyword search on the same week, with the two matching records scrolled into view.
                    main.UnlockSearchBox.Text = "教程";
                    await Task.Delay(450);
                    main.ContentScroll.ScrollToVerticalOffset(main.ContentScroll.VerticalOffset + 420);
                    await Task.Delay(350);
                    Capture((FrameworkElement)main.Content, Path.Combine(outDir, "04c-unlock-filtered.png"));
                    main.UnlockSearchBox.Text = "";
                    main.ContentScroll.ScrollToVerticalOffset(0);
                    await Task.Delay(250);
                    main.UnlockScopeToday.IsChecked = true;
                    await Task.Delay(200);
                }
                else if (section == "night")
                {
                    // The tour config uses a custom night scope (游戏 + Bilibili group); show the picker.
                    main.NightScopePanel.BringIntoView();
                    await Task.Delay(250);
                    var scopeY = main.NightScopePanel.TransformToAncestor((Visual)main.Content).Transform(new Point(0, 0)).Y;
                    main.ContentScroll.ScrollToVerticalOffset(main.ContentScroll.VerticalOffset + scopeY - 150);
                    await Task.Delay(400);
                    Capture((FrameworkElement)main.Content, Path.Combine(outDir, "03c-night-scope.png"));
                }
            }

            overlay.PrepareOffscreenForTour();
            // Evaluate at a fixed daytime moment so the screenshot is deterministic: Steam is below its own
            // 30-minute limit (23 min) but the 游戏 category total (53/50 min) is exhausted.
            var decision = RuleEvaluator.EvaluateApp(app.Service.Config, app.Service.Usage, "steam.exe", new DateTime(2026, 12, 27, 10, 0, 0));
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

            // The rename dialog, rendered offscreen with the tour's synthetic category.
            try
            {
                var rename = new CategoryRenameWindow("娱乐", new[] { "娱乐", "学习", "工作", "社交", "游戏", "其他" }, 2, 60)
                {
                    ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -30000, Top = -30000,
                };
                rename.Show();
                await Task.Delay(400);
                Capture((FrameworkElement)rename.Content, Path.Combine(outDir, "10-category-rename.png"));
                rename.Close();
            }
            catch (Exception ex)
            {
                AppLog.Write("ui tour rename capture failed: " + ex.Message);
            }

            // Render the reminder toast offscreen (tour mode never starts the guard, so no real reminders fire).
            try
            {
                var toast = new ReminderToastWindow
                {
                    ShowInTaskbar = false, ShowActivated = false,
                    WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000,
                };
                toast.TitleText.Text = "锚点 · 今日额度只剩 3 分钟";
                toast.MessageText.Text = "「哔哩哔哩」今天额度只剩约 3 分钟。到 100% 后会进入拦截，记得保存并收尾。";
                toast.Show();
                await Task.Delay(350);
                Capture((FrameworkElement)toast.Content, Path.Combine(outDir, "09-reminder-toast.png"));
                toast.Close();
            }
            catch (Exception ex)
            {
                AppLog.Write("ui tour toast capture failed: " + ex.Message);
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
            // Bilibili desktop + website share one service group and one 30-minute daily quota.
            if (!cfg.AppRules.Any(r => RuleEvaluator.NormalizeProcessName(r.ProcessName) == "bilibili.exe"))
            {
                cfg.AppRules.Add(new AppRule { ProcessName = "bilibili.exe", DisplayName = "哔哩哔哩", Enabled = true, DailyLimitMinutes = 30, ServiceGroup = "bilibili" });
            }
            foreach (var rule in cfg.SiteRules)
            {
                var d = RuleEvaluator.NormalizeDomain(rule.Domain);
                if (d == "bilibili.com")
                {
                    rule.Enabled = true;
                    rule.DailyLimitMinutes = 30;
                    rule.BlockedWindows = new List<TimeWindow> { new() { Start = "23:00", End = "07:00" } };
                    rule.ServiceGroup = "bilibili";
                }
                else if (d == "douyin.com" || d == "youtube.com")
                {
                    rule.Enabled = true;
                    rule.DailyLimitMinutes = 30;
                }
            }
            cfg.ServiceCategories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["group:bilibili"] = "娱乐",
                ["app:steam.exe"] = "游戏",
                ["app:leagueclientux.exe"] = "游戏",
                ["site:douyin.com"] = "娱乐",
                ["site:youtube.com"] = "学习",
                ["app:msedge.exe"] = "学习",
                ["app:notepad.exe"] = "工作",
                ["app:wechat.exe"] = "社交",
            };
            // Shared category quotas: 娱乐 55/60 (still allowed), 游戏 53/50 (blocked), 学习 42/45 (still allowed).
            cfg.CategoryLimits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["娱乐"] = 60,
                ["游戏"] = 50,
                ["学习"] = 45,
            };
            // Demo night scope: only the 游戏 category plus the Bilibili service group.
            cfg.NightLock.Enabled = true;
            cfg.NightLock.Start = "00:00";
            cfg.NightLock.End = "07:00";
            cfg.NightLock.ScopeAll = false;
            cfg.NightLock.ScopeCategories = new List<string> { "游戏" };
            cfg.NightLock.ScopeTargets = new List<string> { "group:bilibili" };
            // Demo AI review page. Nothing is sent anywhere during the tour.
            cfg.Ai.ReviewEnabled = true;
        });

        // Synthetic usage for the screenshots only (23/30 min Steam, 30/30 League, 12/30 Bilibili, …).
        Accumulate(() => service.RecordAppTick("steam.exe", 5), 276);
        Accumulate(() => service.RecordAppTick("leagueclientux.exe", 5), 360);
        Accumulate(() => service.RecordAppTick("bilibili.exe", 5), 156);
        Accumulate(() => service.HeartbeatSite("www.bilibili.com", 5), 144);
        Accumulate(() => service.HeartbeatSite("douyin.com", 5), 360);
        Accumulate(() => service.HeartbeatSite("youtube.com", 5), 360);
        // Tracked foreground time for apps with no rule at all, so the daily detail list shows them too.
        Accumulate(() => service.RecordAppTick("msedge.exe", 5), 152);
        Accumulate(() => service.RecordAppTick("notepad.exe", 5), 64);
        Accumulate(() => service.RecordAppTick("wechat.exe", 5), 36);

        // One already-spent ticket so the records view and remaining-ticket counter have content.
        service.StartUnlock("site:bilibili.com");
        service.CompleteUnlockWithoutAi("site:bilibili.com", "查一下教程里讲的那段写法，十分钟后回来。");
        // A visible wait for the unlock-flow screenshot.
        service.UpdateConfig(cfg => cfg.UnlockWaitSeconds = 30);

        // Past six days for the history page (synthetic demo data). Today comes from the seeded live usage above.
        var past = new (int Steam, int League, int BiliApp, int BiliSite, int Douyin, int Youtube, int Edge, int Notepad, int Wechat)[]
        {
            (20, 15, 8, 10, 12, 10, 12, 5, 2),
            (30, 25, 12, 12, 18, 15, 14, 6, 4),
            (12, 10, 6, 6, 8, 8, 10, 4, 3),
            (35, 30, 15, 14, 20, 18, 18, 8, 2),
            (18, 20, 10, 9, 14, 12, 13, 5, 3),
            (25, 22, 13, 11, 16, 14, 15, 6, 4),
        };
        var today = service.Now.Date;
        var store = new AnchorStore(new AnchorPaths(service.RootDir));
        for (var i = 0; i < past.Length; i++)
        {
            var p = past[i];
            var day = today.AddDays(-(past.Length - i));
            var unlocks = new List<UnlockRecord>();
            if (i == 1)
            {
                unlocks.Add(new UnlockRecord
                {
                    At = day.AddHours(21).AddMinutes(10), Target = "site:youtube.com", TargetName = "YouTube",
                    Reason = "看一个课程视频，补一下没听懂的地方。", DurationMinutes = 10,
                });
            }
            else if (i == 3)
            {
                unlocks.Add(new UnlockRecord
                {
                    At = day.AddHours(14).AddMinutes(5), Target = "app:steam.exe", TargetName = "Steam",
                    Reason = "午休时和朋友打一局，半小时后回来。", DurationMinutes = 15,
                });
            }
            else if (i == 5)
            {
                unlocks.Add(new UnlockRecord
                {
                    At = day.AddHours(9).AddMinutes(40), Target = "group:bilibili", TargetName = "哔哩哔哩",
                    Reason = "查一下教程里讲的那段写法。", DurationMinutes = 10,
                    AiChecked = true, AiApproved = true, AiComment = "理由具体，先给 10 分钟。", AiModel = "deepseek-chat",
                });
            }
            store.SaveUsage(new DailyUsage
            {
                Date = day.ToString("yyyy-MM-dd"),
                AppSeconds = new Dictionary<string, int>
                {
                    ["steam.exe"] = p.Steam * 60, ["leagueclientux.exe"] = p.League * 60,
                    ["bilibili.exe"] = p.BiliApp * 60, ["msedge.exe"] = p.Edge * 60,
                    ["notepad.exe"] = p.Notepad * 60, ["wechat.exe"] = p.Wechat * 60,
                    ["explorer.exe"] = 7 * 60,
                },
                SiteSeconds = new Dictionary<string, int>
                {
                    ["bilibili.com"] = p.BiliSite * 60, ["douyin.com"] = p.Douyin * 60, ["youtube.com"] = p.Youtube * 60,
                },
                Unlocks = unlocks,
                BlocksToday = i % 3,
            });
        }

        // Older synthetic days so the last completed week / previous month have a realistic month view.
        for (var i = 6; i < 40; i++)
        {
            var day = today.AddDays(-(i + 1));
            var unlocks = new List<UnlockRecord>();
            if (i % 4 == 2)
            {
                unlocks.Add(new UnlockRecord
                {
                    At = day.AddHours(21).AddMinutes(15), Target = "app:steam.exe", TargetName = "Steam",
                    Reason = "和朋友打完这一局，大约十分钟，结束后就去洗漱。", DurationMinutes = 10,
                });
            }
            store.SaveUsage(new DailyUsage
            {
                Date = day.ToString("yyyy-MM-dd"),
                AppSeconds = new Dictionary<string, int>
                {
                    ["steam.exe"] = (12 + (i * 7) % 22) * 60,
                    ["leagueclientux.exe"] = (8 + (i * 5) % 18) * 60,
                    ["bilibili.exe"] = (5 + (i * 3) % 10) * 60,
                    ["msedge.exe"] = (10 + (i * 2) % 9) * 60,
                    ["notepad.exe"] = (4 + i % 4) * 60,
                    ["wechat.exe"] = (2 + i % 3) * 60,
                },
                SiteSeconds = new Dictionary<string, int>
                {
                    ["bilibili.com"] = (5 + (i * 2) % 9) * 60,
                    ["douyin.com"] = (8 + (i * 4) % 12) * 60,
                    ["youtube.com"] = (8 + (i * 3) % 12) * 60,
                },
                Unlocks = unlocks,
                BlocksToday = i % 3,
            });
        }

        // A synthetic saved review (never generated by a network call) so the review page has a real layout to inspect.
        var (weekStart, weekEnd) = UsagePeriodBuilder.LastCompletedWeek(today);
        service.SaveReview(new SavedReview
        {
            Kind = "week", PeriodStart = weekStart, PeriodEnd = weekEnd,
            PeriodLabel = UsagePeriodBuilder.RangeLabel(weekStart, weekEnd), GeneratedAt = service.Now.AddMinutes(-5),
            Model = "deepseek-chat",
            Summary = "整体节奏比上一周更稳：游戏与视频的日均用时都有回落，说明限额在起作用。不过周末仍有两个晚上触顶，深夜解锁值得留意。下一步可以先把 Steam 的每日限额收紧 10 分钟，再观察一周；YouTube 和游戏分类的调整可以根据你的学习安排二选一，不必一次全改。",
            Highlights = new()
            {
                "Steam 日均用时比上一周下降，说明你开始按计划收尾。",
                "解锁理由开始写清具体要做什么，比“再玩一会儿”更有效。",
            },
            Improvements = new()
            {
                "游戏分类有几天超过 50 分钟，周末更容易触顶。",
                "深夜仍有解锁，建议把需要做的事情提前到白天完成。",
            },
            UnlockReasons = "本周解锁主要集中在游戏与视频；理由里有具体的课程与朋友对局，也有一次比较笼统。周五、周六晚上更容易发生解锁；如果只是想“再看看”，可以改成一次只解锁最需要的十分钟，并在理由里写清结束条件。",
            Suggestions = new()
            {
                new ReviewSuggestion
                {
                    Kind = "app_limit", Target = "app:steam.exe", Name = "Steam", CurrentMinutes = 30, SuggestedMinutes = 20,
                    Reason = "本周多天在 30 分钟附近触顶，先收紧 10 分钟，观察一周是否仍够用。",
                },
                new ReviewSuggestion
                {
                    Kind = "site_limit", Target = "site:youtube.com", Name = "YouTube", CurrentMinutes = 30, SuggestedMinutes = 20,
                    Reason = "视频用时集中在晚间，先把每日限额降到 20 分钟，减少无意识续看。",
                },
                new ReviewSuggestion
                {
                    Kind = "category_limit", Target = "游戏", Name = "游戏", CurrentMinutes = 50, SuggestedMinutes = 45,
                    Reason = "游戏分类有几天触顶，先小幅收紧 5 分钟，不必一次改太多。",
                },
            },
        });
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
