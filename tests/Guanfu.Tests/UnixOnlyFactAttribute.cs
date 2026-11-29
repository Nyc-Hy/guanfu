namespace Guanfu.Tests;

/// <summary>
/// 只在类 Unix 上跑的用例：依赖 /bin/sh 与 POSIX 权限、信号，Windows 上本来就没法跑。
///
/// 以前这类用例在方法开头写 `if (OperatingSystem.IsWindows()) return;`，
/// 结果是报告里一颗绿的勾 —— 看着像跑过了，其实一条断言都没执行。
/// 显式跳过，「没跑」在报告里才看得见。
/// </summary>
public sealed class UnixOnlyFactAttribute : FactAttribute
{
    public UnixOnlyFactAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "只在类 Unix 上跑：依赖 /bin/sh 与 POSIX 权限、信号";
        }
    }
}
