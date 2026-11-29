namespace Guanfu.Tests;

/// <summary>
/// 需要建符号链接的用例。Windows 上没开「开发者模式」、也不是管理员的话，建链会被拒 ——
/// 那是机器的限制，不是代码坏了，显式跳过比报一个莫名的权限错误清楚。
/// </summary>
public sealed class SymbolicLinkFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> Permitted = new(TryCreate);

    public SymbolicLinkFactAttribute()
    {
        if (!Permitted.Value)
        {
            Skip = "这台机器不允许建符号链接（Windows 需要开发者模式或管理员）";
        }
    }

    private static bool TryCreate()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wb-symlink-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var target = Path.Combine(dir, "target.txt");
            File.WriteAllText(target, "probe");
            File.CreateSymbolicLink(Path.Combine(dir, "link.txt"), target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // 探针的收摊失败无所谓，只是一个临时目录
            }
        }
    }
}
