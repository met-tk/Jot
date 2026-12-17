using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Journal.Controls;
using Journal.Models;
using Journal.Services;
using Windows.System;
using Windows.UI.Core;

namespace Journal.Verification
{
    /// <summary>
    /// 核心业务服务（存储卫生、双层备份防挤出、软删除回收站、CJK 多语言分词、增量词云缓存、DI 容器）无头验证套件
    /// 支持命令行运行：dotnet run -c Debug -- --verify-core
    /// </summary>
    public static class CoreServicesVerificationRunner
    {
        public static int RunTests()
        {
            Console.WriteLine("=================================================================");
            Console.WriteLine("    Jot - Core Services & Data Hygiene Headless Verification     ");
            Console.WriteLine("=================================================================");
            Console.WriteLine($"[INFO] Execution Time (UTC): {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}");
            Console.WriteLine();

            int passed = 0;
            int failed = 0;

            void RunTest(string name, Action testAction)
            {
                try
                {
                    Console.Write($"[TEST] {name.PadRight(54)} ... ");
                    testAction();
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine("PASS");
                    Console.ResetColor();
                    passed++;
                }
                catch (Exception ex)
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine("FAIL");
                    Console.ResetColor();
                    Console.WriteLine($"       Error: {ex.Message}");
                    if (ex.InnerException != null)
                    {
                        Console.WriteLine($"       Inner: {ex.InnerException.Message}");
                    }
                    failed++;
                }
            }

            string sandboxRoot = Path.Combine(Path.GetTempPath(), "Jot_VerifyCore_" + Guid.NewGuid().ToString("N"));
            JournalPaths.DataDirectory = sandboxRoot;

            try
            {
                var storage = DiaryStorageService.Instance;
                DiaryIndexService.Instance.InitializeAsync().GetAwaiter().GetResult();

                // CV1: CjkTextHelper 与字数统计准确性
                RunTest("CV1: CJK Multi-Script Word Count & Timestamp Stripping", () =>
                {
                    // Basic CJK (2) + Kana (2) + Hangul (2) + English words (2) = 8, plus 2 timestamps ignored in word count
                    string sample = "[09:15] 晨跑 かな 한글 Morning run [21:30]";
                    int wordCount = storage.CalculateWordCount(sample);
                    int tsCount = storage.CountTimestamps(sample);

                    if (wordCount != 8)
                        throw new Exception($"Expected 8 words, got {wordCount}");
                    if (tsCount != 2)
                        throw new Exception($"Expected 2 timestamps, got {tsCount}");
                });

                // CV2: 摘要与标题提取去重验证
                RunTest("CV2: Summary & Title Extraction Without Duplication", () =>
                {
                    string md = "# 春日海边漫步\n[14:20] 海风拂面，阳光温暖。今天沿着海岸线走了五公里。";
                    var summary = storage.ExtractSummary(md);
                    string title = summary.Headline;
                    string preview = summary.RemainingExcerpt;
                    if (title != "春日海边漫步")
                        throw new Exception($"Expected title '春日海边漫步', got '{title}'");
                    if (preview.Contains("春日海边漫步"))
                        throw new Exception($"Preview should not duplicate title, got '{preview}'");
                    if (!preview.StartsWith("海风拂面"))
                        throw new Exception($"Expected preview to start with body text, got '{preview}'");
                });

                // CV3: 只读路径查询与加载严禁产生空目录副作用 (D-01)
                RunTest("CV3: Read-Only GetDiaryPath Zero Empty-Directory Side Effect", () =>
                {
                    DateTime probeDate = new DateTime(1999, 11, 23);
                    string path = storage.GetDiaryPath(probeDate);
                    string monthDir = Path.GetDirectoryName(path)!;

                    if (Directory.Exists(monthDir))
                        throw new Exception($"GetDiaryPath(ensureDirectory: false) must not create directory '{monthDir}'");

                    string content = storage.LoadDiaryContentAsync(probeDate).GetAwaiter().GetResult();
                    if (!string.IsNullOrEmpty(content))
                        throw new Exception("Expected empty content for non-existent date");
                    if (Directory.Exists(monthDir))
                        throw new Exception($"LoadDiaryContentAsync on non-existent date must not create directory '{monthDir}'");

                    // 显式创建空目录后验证 CleanupEmptyDirectories
                    Directory.CreateDirectory(monthDir);
                    storage.CleanupEmptyDirectories();
                    if (Directory.Exists(monthDir))
                        throw new Exception("CleanupEmptyDirectories failed to remove empty {yyyy}/{MM} directory");
                });

                // CV4: 双层配额备份修剪防挤出验证 (D-03)
                RunTest("CV4: Dual-Quota PruneBackups Preserves Historical Dates", () =>
                {
                    string backupDir = storage.BackupDirectory;
                    Directory.CreateDirectory(backupDir);

                    // 历史日期 2024-01-10 有 2 个快照
                    var h1 = Path.Combine(backupDir, "2024-01-10_080000.bak.md");
                    var h2 = Path.Combine(backupDir, "2024-01-10_090000.bak.md");
                    File.WriteAllText(h1, "hist1");
                    File.WriteAllText(h2, "hist2");
                    File.SetLastWriteTimeUtc(h1, new DateTime(2024, 1, 10, 8, 0, 0, DateTimeKind.Utc));
                    File.SetLastWriteTimeUtc(h2, new DateTime(2024, 1, 10, 9, 0, 0, DateTimeKind.Utc));

                    // 当天 2026-03-15 突发产生 6 个快照
                    for (int i = 1; i <= 6; i++)
                    {
                        var p = Path.Combine(backupDir, $"2026-03-15_10000{i}.bak.md");
                        File.WriteAllText(p, $"today{i}");
                        File.SetLastWriteTimeUtc(p, new DateTime(2026, 3, 15, 10, 0, i, DateTimeKind.Utc));
                    }

                    // 执行双层修剪：单日上限 2，全局上限 6
                    storage.PruneBackups(maxTotalBackups: 6, maxPerDayBackups: 2);

                    var remaining = Directory.GetFiles(backupDir, "*.bak.md").Select(Path.GetFileName).ToList();
                    int histCount = remaining.Count(f => f != null && f.StartsWith("2024-01-10_"));
                    int todayCount = remaining.Count(f => f != null && f.StartsWith("2026-03-15_"));

                    if (histCount != 2)
                        throw new Exception($"Historical date backups were evicted! Expected 2, got {histCount}");
                    if (todayCount != 2)
                        throw new Exception($"Single-day quota failed! Expected 2 remaining for 2026-03-15, got {todayCount}");
                });

                // CV5: 软删除回收站完整生命周期验证 (D-03 / P2.1)
                RunTest("CV5: Trash Soft-Delete, Restore & Empty Lifecycle", () =>
                {
                    DateTime targetDate = new DateTime(2026, 2, 14);
                    string originalText = "# 情人节随笔\n[20:00] 晚风温柔，记录美好夜晚。";
                    storage.SaveDiaryContentAsync(targetDate, originalText).GetAwaiter().GetResult();

                    // 软删除移入 Trash
                    File.SetLastWriteTimeUtc(storage.GetDiaryPath(targetDate), DateTime.UtcNow.AddYears(-1));
                    storage.DeleteDiaryFile(targetDate);
                    if (File.Exists(storage.GetDiaryPath(targetDate)))
                        throw new Exception("Original diary file should be moved out after DeleteDiaryFile");

                    if (storage.PruneExpiredTrash(30) != 0)
                        throw new Exception("Newly deleted old diary was pruned before the retention period elapsed");
                    var trashItems = storage.GetTrashItems();
                    if (trashItems.Count != 1 || trashItems[0].DiaryDate != targetDate)
                        throw new Exception($"Expected 1 trash item for {targetDate:yyyy-MM-dd}, got {trashItems.Count}");

                    // 从回收站恢复
                    bool restored = storage.RestoreFromTrashAsync(trashItems[0].FilePath).GetAwaiter().GetResult();
                    if (!restored)
                        throw new Exception("RestoreFromTrashAsync returned false, expected true");

                    string restoredContent = storage.LoadDiaryContentAsync(targetDate).GetAwaiter().GetResult();
                    if (restoredContent != originalText)
                        throw new Exception("Restored content does not match original content");
                    var restoredEntry = DiaryIndexService.Instance.GetEntryAsync(targetDate).GetAwaiter().GetResult();
                    if (restoredEntry?.FullPath != storage.GetDiaryPath(targetDate))
                        throw new Exception("Restored entry was not indexed in the verification directory");

                    // 再次删除并测试清空回收站
                    storage.DeleteDiaryFile(targetDate);
                    int emptied = storage.EmptyTrash();
                    if (emptied != 1 || storage.GetTrashItems().Count != 0)
                        throw new Exception("EmptyTrash failed to remove all trash files");
                });

                // CV6: WordCloudAnalyzerService 增量缓存与时段提取验证 (P-03)
                RunTest("CV6: WordCloudAnalyzerService Incremental Digest Caching", () =>
                {
                    var analyzer = new WordCloudAnalyzerService();
                    DateTime d1 = new DateTime(2026, 3, 1);
                    string text1 = "[08:30] 晨跑锻炼，今天完成了架构重构与代码复盘。[22:15] 深夜读书思考。";
                    storage.SaveDiaryContentAsync(d1, text1).GetAwaiter().GetResult();
                    DateTime lastMod = File.GetLastWriteTime(storage.GetDiaryPath(d1));

                    var entries = new List<DiaryEntry>
                    {
                        new DiaryEntry
                        {
                            Date = d1,
                            WordCount = storage.CalculateWordCount(text1),
                            TimestampsCount = 2,
                            LastModified = lastMod
                        }
                    };

                    var r1 = analyzer.AnalyzeEntriesAsync(entries, storage, topK: 10).GetAwaiter().GetResult();
                    if (r1.HourlyCounts[8] != 1 || r1.HourlyCounts[22] != 1)
                        throw new Exception("Hourly rhythm counts failed to capture [08:30] and [22:15]");
                    if (!r1.TopWords.Any(w => w.Word == "晨跑" || w.Word == "重构" || w.Word == "架构"))
                        throw new Exception("WordCloud analyzer failed to extract expected CJK lexicon words");

                    // 第二次调用直接命中 _digestCache
                    var r2 = analyzer.AnalyzeEntriesAsync(entries, storage, topK: 10).GetAwaiter().GetResult();
                    if (r2.TopWords.Count != r1.TopWords.Count || r2.ContentMap[d1] != text1)
                        throw new Exception("Cached digest result mismatch on second invocation");
                });

                // CV7: DI 服务容器解析验证 (A-04)
                RunTest("CV7: App.Services DI Container Resolution", () =>
                {
                    var resolvedStorage = App.GetService<IDiaryStorageService>();
                    var resolvedIndex = App.GetService<IDiaryIndexService>();
                    var resolvedWordCloud = App.GetService<WordCloudAnalyzerService>();

                    if (resolvedStorage == null || resolvedIndex == null || resolvedWordCloud == null)
                        throw new Exception("App.GetService<T>() returned null for core registered services");
                });

                // CV8: AppSettings 边缘羽化开关默认值、旧版 JSON 兼容反序列化与 Clone 状态拷贝
                RunTest("CV8: AppSettings IsScrollEdgeFadeEnabled Default, JSON & Clone", () =>
                {
                    var defaults = new AppSettings();
                    if (!defaults.IsScrollEdgeFadeEnabled)
                        throw new Exception("Default AppSettings.IsScrollEdgeFadeEnabled must be true");

                    // 缺少 IsScrollEdgeFadeEnabled 字段的旧版 JSON 反序列化应保持默认 true
                    const string legacyJson = """
                        {
                          "IsSoundEnabled": false,
                          "ThemeAmbiance": "WarmPaper",
                          "FontSize": 16.0
                        }
                        """;
                    var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                    var deserializedLegacy = JsonSerializer.Deserialize<AppSettings>(legacyJson, jsonOptions)
                        ?? throw new Exception("Legacy AppSettings JSON deserialized to null");

                    if (!deserializedLegacy.IsScrollEdgeFadeEnabled)
                        throw new Exception("Legacy JSON without IsScrollEdgeFadeEnabled must deserialize with true");

                    // Clone() 准确拷贝 true 与 false 两种状态
                    deserializedLegacy.IsScrollEdgeFadeEnabled = true;
                    var clonedTrue = deserializedLegacy.Clone();
                    if (!clonedTrue.IsScrollEdgeFadeEnabled || ReferenceEquals(clonedTrue, deserializedLegacy))
                        throw new Exception("Clone() failed to copy IsScrollEdgeFadeEnabled=true onto new instance");

                    deserializedLegacy.IsScrollEdgeFadeEnabled = false;
                    var clonedFalse = deserializedLegacy.Clone();
                    if (clonedFalse.IsScrollEdgeFadeEnabled || ReferenceEquals(clonedFalse, deserializedLegacy))
                        throw new Exception("Clone() failed to copy IsScrollEdgeFadeEnabled=false onto new instance");

                    // 显式序列化为 false 的 JSON 也应准确反序列化为 false
                    const string disabledJson = """{ "IsScrollEdgeFadeEnabled": false }""";
                    var deserializedDisabled = JsonSerializer.Deserialize<AppSettings>(disabledJson, jsonOptions)
                        ?? throw new Exception("Disabled AppSettings JSON deserialized to null");
                    if (deserializedDisabled.IsScrollEdgeFadeEnabled)
                        throw new Exception("JSON with IsScrollEdgeFadeEnabled=false must deserialize as false");
                });

                RunTest("CV9: Pinyin KEAI1 and rapid independent taps", () =>
                {
                    var clicks = new List<VirtualKey>();
                    var input = new EditorKeyboardInput((key, release) =>
                    {
                        if (release || EditorKeyboardInput.GetSound(key, composing: true) != EditorKeySound.Click)
                            throw new Exception("Unexpected feedback for a short tap");
                        clicks.Add(key);
                    });
                    string keys = "KEAI1" + new string('K', 50);
                    foreach (char key in keys)
                    {
                        input.ProcessRawKey(1, 0, 0, (VirtualKey)key);
                        input.ProcessRawKey(1, 0, 1, (VirtualKey)key);
                    }
                    if (!clicks.SequenceEqual(keys.Select(c => (VirtualKey)c)))
                        throw new Exception("Missing or duplicated tap feedback");
                });

                RunTest("CV10: IME selection, newline, special and modifier keys", () =>
                {
                    if (EditorKeyboardInput.GetSound(VirtualKey.Enter, true) != EditorKeySound.Click ||
                        EditorKeyboardInput.GetSound(VirtualKey.Enter, false) != EditorKeySound.Enter)
                        throw new Exception("IME confirmation must not ring the newline bell");
                    foreach (var key in new[] { VirtualKey.Space, VirtualKey.Tab, VirtualKey.Back, VirtualKey.Delete })
                        if (EditorKeyboardInput.GetSound(key, true) != EditorKeySound.Special)
                            throw new Exception($"Missing special key feedback for {key}");
                    foreach (var key in new[] { VirtualKey.Shift, VirtualKey.Left, VirtualKey.Escape, VirtualKey.Control })
                        if (EditorKeyboardInput.GetSound(key, false) != EditorKeySound.Click)
                            throw new Exception($"Missing key feedback for {key}");
                });

                RunTest("CV11: Held keys sound only on press and release", () =>
                {
                    var events = new List<(VirtualKey Key, bool Release)>();
                    var input = new EditorKeyboardInput((key, release) => events.Add((key, release)));
                    foreach (var key in new[] { VirtualKey.K, VirtualKey.Space, VirtualKey.Back, VirtualKey.Enter })
                    {
                        events.Clear();
                        input.ProcessRawKey(1, 0, 1, key);
                        for (int i = 0; i < 100; i++) input.ProcessRawKey(1, 0, 0, key);
                        if (!events.SequenceEqual([(key, false)]))
                            throw new Exception($"Holding {key} produced {events.Count} sounds before release");
                        input.ProcessRawKey(1, 0, 1, key);
                        input.ProcessRawKey(1, 0, 1, key);
                        if (!events.SequenceEqual([(key, false), (key, true)]))
                            throw new Exception($"Missing or duplicate release for {key}");
                    }
                });

                RunTest("CV12: Overlapping keys, extended keys, devices and focus loss", () =>
                {
                    var events = new List<(VirtualKey Key, bool Release)>();
                    var input = new EditorKeyboardInput((key, release) => events.Add((key, release)));
                    input.ProcessRawKey(1, 0xff, 0, VirtualKey.K);
                    input.ProcessRawKey(1, 0, 0, (VirtualKey)0xff);
                    input.ProcessRawKey(1, 0x1c, 0, VirtualKey.Enter);
                    input.ProcessRawKey(1, 0x1c, 2, VirtualKey.Enter);
                    input.ProcessRawKey(1, 0x1c, 2, VirtualKey.Enter);
                    input.ProcessRawKey(2, 0x1c, 2, VirtualKey.Enter);
                    input.ProcessRawKey(1, 0x1c, 1, VirtualKey.Enter);
                    input.ProcessRawKey(2, 0x1c, 3, VirtualKey.Enter);
                    if (events.Count != 3 || events.Any(e => e != (VirtualKey.Enter, false)))
                        throw new Exception("Main Enter, keypad Enter and separate keyboards must be independent");
                    input.ProcessRawKey(1, 0x1c, 3, VirtualKey.Enter);
                    if (events.Count != 4 || events[^1] != (VirtualKey.Enter, true))
                        throw new Exception("Missing extended key release");

                    events.Clear();
                    input.ProcessRawKey(1, 0x25, 0, VirtualKey.K);
                    input.ProcessRawKey(1, 0x25, 0, VirtualKey.K);
                    input.ProcessRawKey(1, 0x12, 0, VirtualKey.E);
                    input.Stop();
                    input.ProcessRawKey(1, 0x25, 1, VirtualKey.K);
                    input.ProcessRawKey(1, 0x12, 0, VirtualKey.E);
                    if (!events.SequenceEqual([(VirtualKey.K, false), (VirtualKey.E, false), (VirtualKey.E, false)]))
                        throw new Exception("Focus loss left a pending release or blocked a new press");
                });

                RunTest("CV13: XAML fallback repeats and packed repeat counts", () =>
                {
                    var events = new List<bool>();
                    var input = new EditorKeyboardInput((_, release) => events.Add(release));
                    var down = new CorePhysicalKeyStatus { ScanCode = 0x25, RepeatCount = 1 };
                    var repeat = down;
                    repeat.WasKeyDown = true;
                    var up = repeat;
                    up.IsKeyReleased = true;
                    input.ProcessPreviewKey(VirtualKey.K, repeat);
                    input.ProcessPreviewKey(VirtualKey.K, up);
                    input.ProcessPreviewKey(VirtualKey.K, down);
                    for (int i = 0; i < 50; i++) input.ProcessPreviewKey(VirtualKey.K, repeat);
                    if (!events.SequenceEqual([false])) throw new Exception("XAML repeated while held");
                    input.ProcessPreviewKey(VirtualKey.K, up);
                    down.RepeatCount = 3;
                    input.ProcessPreviewKey(VirtualKey.K, down);
                    input.ProcessPreviewKey(VirtualKey.K, up);
                    if (!events.SequenceEqual([false, true, false, true]))
                        throw new Exception("XAML did not pair the press and release");
                });
            }
            finally
            {
                DiaryIndexService.Instance.CloseConnectionAsync().GetAwaiter().GetResult();
                try
                {
                    if (Directory.Exists(sandboxRoot))
                    {
                        Directory.Delete(sandboxRoot, recursive: true);
                    }
                }
                catch { }
            }

            Console.WriteLine();
            Console.WriteLine("=================================================================");
            Console.WriteLine($"[SUMMARY] Core Verification Total: {passed + failed}, Passed: {passed}, Failed: {failed}");
            Console.WriteLine("=================================================================");

            return failed == 0 ? 0 : 1;
        }
    }
}
