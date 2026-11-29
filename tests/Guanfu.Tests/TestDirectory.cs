using Microsoft.Data.Sqlite;

namespace Guanfu.Tests;

/// <summary>
/// 测试临时目录的收摊。
///
/// Windows 上 <c>Directory.Delete(path, recursive: true)</c> 有两个坑，
/// ubuntu / macOS 上都不出现，所以以前没人管：
/// - 连接池里的空闲 SQLite 连接还握着 .db / -wal / -shm —— 得先清连接池；
/// - git 对象文件是只读的 —— 得先去掉只读属性。
/// </summary>
internal static class TestDirectory
{
    /// <summary>建一个新的空临时目录。</summary>
    public static string Create(string prefix)
    {
        var path = Reserve(prefix);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>预留一个还不存在的临时路径（调用方自己决定往里面写什么）。</summary>
    public static string Reserve(string prefix) =>
        Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));

    public static void Delete(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        // 清完之后偶发还有句柄没放干净，给几次机会：
        // 杀掉的子进程刚退出、ClearAllPools 之后池里的物理连接还在后台关、
        // 杀毒软件正在扫刚建出来的库文件。整摊单测并行跑、机器吃紧的时候，
        // 两三次几十毫秒的重试不够（全量里偶发就是这儿炸的）—— 最多等三秒左右。
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                DeleteCore(path);
                return;
            }
            catch (IOException) when (attempt < 9)
            {
                Thread.Sleep(Math.Min(attempt * 100, 400));
            }
            catch (UnauthorizedAccessException) when (attempt < 9)
            {
                Thread.Sleep(Math.Min(attempt * 100, 400));
            }
        }
    }

    private static void DeleteCore(string path)
    {
        // 连接池是进程级的：别的测试类正在用的连接不受影响（用完归还时直接关掉，
        // 下次再开新的）。
        SqliteConnection.ClearAllPools();

        if (Directory.Exists(path))
        {
            ClearReadOnly(path);
            Directory.Delete(path, recursive: true);
        }
        else if (File.Exists(path))
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);

            // 一个库不止一个文件：WAL 模式下还有 -wal / -shm，回滚日志是 -journal。
            // 只删 .db 的话旁边的小文件会一直躺在临时目录里。
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            {
                File.Delete(path + suffix);
            }
        }
    }

    private static void ClearReadOnly(string root)
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
        }
    }
}
