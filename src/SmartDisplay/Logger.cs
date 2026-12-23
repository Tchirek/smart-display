using System.Text;

namespace SmartDisplay;

internal static class Logger
{
    private static readonly object Gate = new();
    private static bool _initialized;

    public static void Init(int retentionDays)
    {
        lock (Gate)
        {
            if (_initialized) return;
            Directory.CreateDirectory(AppPaths.LogDir);
            _initialized = true;

            try
            {
                var cutoff = DateTime.Now.AddDays(-Math.Max(1, retentionDays));
                foreach (var file in Directory.GetFiles(AppPaths.LogDir, "smartdisplay-*.log"))
                {
                    if (File.GetLastWriteTime(file) < cutoff)
                    {
                        File.Delete(file);
                    }
                }
            }
            catch
            {
                // 清理旧日志失败不影响主流程
            }
        }
    }

    public static void Info(string message) => Write("INFO ", message);
    public static void Warn(string message) => Write("WARN ", message);
    public static void Error(string message) => Write("ERROR", message);

    public static void Error(string message, Exception ex) => Write("ERROR", message + " :: " + ex);

    private static void Write(string level, string message)
    {
        lock (Gate)
        {
            try
            {
                if (!_initialized)
                {
                    Directory.CreateDirectory(AppPaths.LogDir);
                    _initialized = true;
                }
                string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}";
                string file = Path.Combine(AppPaths.LogDir, $"smartdisplay-{DateTime.Now:yyyyMMdd}.log");
                File.AppendAllText(file, line, new UTF8Encoding(false));
            }
            catch
            {
                // 日志失败时静默，不能影响显示切换
            }
        }
    }
}
