using System.Text.Json;
using System.Text.Json.Serialization;
using ClassIsland.ClassRecorderPlugin.Models;
using Microsoft.Extensions.Logging;

namespace ClassIsland.ClassRecorderPlugin.Services;

/// <summary>
/// 负责加载、保存插件设置，并在设置变更后自动持久化。
/// </summary>
public class RecorderSettingsService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ILogger<RecorderSettingsService> _logger;
    private readonly string _settingsPath;
    private readonly object _saveGate = new();
    private CancellationTokenSource? _pendingSave;
    private bool _isLoaded;

    public RecorderSettingsService(RecorderPluginContext pluginContext,
        ILogger<RecorderSettingsService> logger)
    {
        _logger = logger;
        ConfigFolder = pluginContext.ConfigFolder;
        _settingsPath = Path.Combine(ConfigFolder, "Settings.json");
        var existed = File.Exists(_settingsPath);
        Settings = Load();
        Settings.Normalize();
        _isLoaded = true;
        Settings.PropertyChanged += (_, _) => ScheduleSave();

        // 首次运行时把默认设置落盘，方便用户直接查看/备份配置。
        if (!existed)
            Save();
    }

    /// <summary>插件配置目录。</summary>
    public string ConfigFolder { get; }

    public RecorderSettings Settings { get; }

    private RecorderSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath);
                var settings = JsonSerializer.Deserialize<RecorderSettings>(json, SerializerOptions);
                if (settings != null)
                {
                    return settings;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "加载上课录制插件设置失败，将使用默认设置。");
        }

        return new RecorderSettings();
    }

    private void ScheduleSave()
    {
        if (!_isLoaded)
            return;

        lock (_saveGate)
        {
            var previous = _pendingSave;
            var next = new CancellationTokenSource();
            _pendingSave = next;

            // 只取消、不释放：上一次的保存任务可能还没开始执行 Task.Delay，
            // 此时释放 CTS 会让它注册取消回调时抛 ObjectDisposedException。
            // CTS 没有定时器或等待句柄时交给 GC 回收即可。
            previous?.Cancel();

            var token = next.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(300, token).ConfigureAwait(false);
                    Save();
                }
                catch (OperationCanceledException)
                {
                    // 设置仍在变化，等待下一次保存。
                }
            }, token);
        }
    }

    /// <summary>
    /// 立即保存设置。
    /// </summary>
    public void Save()
    {
        // 防抖保存与退出时的保存可能并发，串行化以免同时写同一个文件。
        lock (_saveGate)
        {
            try
            {
                var json = JsonSerializer.Serialize(Settings, SerializerOptions);
                AtomicFile.WriteAllText(_settingsPath, json);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "保存上课录制插件设置失败。");
            }
        }
    }
}
