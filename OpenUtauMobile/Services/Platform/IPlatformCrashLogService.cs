using System;
using System.Collections.Generic;
using System.IO.Compression;
using System.Threading.Tasks;

namespace OpenUtauMobile.Services.Platform;

/// <summary>由平台宿主提供的异常退出记录收集与导出能力。</summary>
public interface IPlatformCrashLogService
{
    /// <summary>收集尚未处理的历史异常退出记录。</summary>
    Task CollectPreviousExitAsync();

    /// <summary>统计指定本地日期的异常退出记录。</summary>
    int GetRecordCount(DateOnly date);

    /// <summary>将所选日期的异常退出记录和当前设备信息写入日志压缩包。</summary>
    void AddToArchive(ZipArchive archive, IReadOnlySet<DateOnly> dates);
}
