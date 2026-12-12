using System.Text;

namespace ClassIsland.ClassRecorderPlugin.Services;

/// <summary>
/// 以「写临时文件 + 替换」的方式写入文本，避免进程在写入过程中退出导致文件被截断。
/// </summary>
internal static class AtomicFile
{
    public static void WriteAllText(string path, string content)
    {
        var folder = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(folder))
            Directory.CreateDirectory(folder);

        var temp = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
                {
                    writer.Write(content);
                    writer.Flush();
                }

                stream.Flush(true);
            }

            if (!File.Exists(path))
            {
                File.Move(temp, path);
                return;
            }

            try
            {
                File.Replace(temp, path, destinationBackupFileName: null);
            }
            catch (IOException)
            {
                // 某些文件系统不支持替换，退回为覆盖移动。
                File.Move(temp, path, overwrite: true);
            }
        }
        catch
        {
            // 写入失败时清掉半截临时文件，不要把垃圾留在配置目录里。
            TryDelete(temp);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 清理失败不应掩盖调用方拿到的原始异常。
        }
    }
}
