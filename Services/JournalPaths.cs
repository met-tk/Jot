using System;
using System.IO;

namespace Journal.Services;

internal static class JournalPaths
{
    // 验证进程在首次解析服务之前指定临时目录，让正文、回收站、设置和索引使用同一份测试数据。
    internal static string DataDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "JournalData");
}
