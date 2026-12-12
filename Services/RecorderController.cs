using Avalonia.Threading;
using ClassIsland.ClassRecorderPlugin.Audio;
using ClassIsland.ClassRecorderPlugin.Models;
using ClassIsland.ClassRecorderPlugin.Views;
using ClassIsland.Core.Abstractions.Services;
using Microsoft.Extensions.Logging;

namespace ClassIsland.ClassRecorderPlugin.Services;

/// <summary>
/// 录音器状态。
/// </summary>
public enum RecorderState
{
    /// <summary>空闲。</summary>
    Idle = 0,

    /// <summary>正在录制。</summary>
    Recording = 1,

    /// <summary>麦克风不可用或正在重试。</summary>
    Unavailable = 2
}

/// <summary>
/// 上课录音的核心：按课表计算录音窗口，驱动麦克风采集、实时编码、滚动存储与意外恢复。
/// </summary>
public class RecorderController : IDisposable
{
    /// <summary>开始录制前提示的提前秒数。</summary>
    private const int PromptLeadSeconds = 5;

    /// <summary>写入/创建录音文件失败后，重启片段前的等待秒数。</summary>
    private const int SegmentRetrySeconds = 30;

    private readonly RecorderSettingsService _settingsService;
    private readonly MicrophoneManager _microphone;
    private readonly StorageService _storage;
    private readonly SessionStore _store;
    private readonly ILessonsService _lessonsService;
    private readonly IExactTimeService _timeService;
    private readonly IProfileService _profileService;
    private readonly ILogger<RecorderController> _logger;

    private readonly object _gate = new();
    private Timer? _timer;
    private RecordingSession? _session;
    private OpusRecordingStream? _liveRecorder;
    private long _nextMicrophoneRetryTicks;
    private string? _lastPromptKey;
    private readonly List<RecordingSession> _pendingResumes = [];
    private int _pendingResumeCount;
    private int _writeFaulted;
    private long _segmentRetryAtTicks;
    private bool _initialized;
    private bool _disposed;
    private RecorderState _state = RecorderState.Idle;
    private string _statusMessage = "待机";

    private OpusRecordingStream? _testRecorder;
    private string _testOutputPath = "";
    private DateTime _testStopAt = DateTime.MinValue;
    private int _audioLevelPermille;

    private int CaptureSampleRate =>
        _microphone.CaptureSampleRate > 0 ? _microphone.CaptureSampleRate : RecorderSettings.SampleRate;

    public RecorderController(RecorderSettingsService settingsService,
        MicrophoneManager microphone,
        StorageService storage,
        SessionStore store,
        ILessonsService lessonsService,
        IExactTimeService timeService,
        IProfileService profileService,
        ILogger<RecorderController> logger)
    {
        _settingsService = settingsService;
        _microphone = microphone;
        _storage = storage;
        _store = store;
        _lessonsService = lessonsService;
        _timeService = timeService;
        _profileService = profileService;
        _logger = logger;
    }

    /// <summary>状态发生变化。</summary>
    public event EventHandler? StateChanged;

    public RecorderState State => _state;

    public string StatusMessage => _statusMessage;

    public bool IsRecording => _session != null;

    /// <summary>当前是否正在试录。</summary>
    public bool IsTestRecording => _testRecorder != null;

    /// <summary>当前麦克风输入电平（0~1），用于界面电平条。</summary>
    public double AudioLevel => Volatile.Read(ref _audioLevelPermille) / 1000.0;

    public RecordingSession? CurrentSession => _session;

    public RecorderSettings Settings => _settingsService.Settings;

    public MicrophoneManager Microphone => _microphone;

    public void Initialize()
    {
        if (_initialized)
            return;

        _initialized = true;
        _microphone.CaptureFailed += OnCaptureFailed;
        _microphone.DevicesChanged += (_, _) => RaiseStateChanged();

        _microphone.RefreshDevices();
        RecoverPendingSessions();
        Purge();

        _timer = new Timer(_ => SafeTick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// 应用退出时调用。若正在录制，则把当前片段正常收尾并保留会话状态，下次启动走恢复流程。
    /// </summary>
    public void Shutdown()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;

            _microphone.SampleSink = null;

            var recorder = _liveRecorder;
            _liveRecorder = null;
            try
            {
                recorder?.Finish();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "退出时结束录音片段失败。");
            }

            var testRecorder = _testRecorder;
            _testRecorder = null;
            try
            {
                testRecorder?.Finish();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "退出时结束试录失败。");
            }
            _testOutputPath = "";

            if (_session != null)
            {
                _logger.LogWarning("应用在录制过程中退出，已保留当前录音，下次启动将转入 recovery 目录并继续录制。");
                _store.Update(_session);
                _session = null;
            }

            _settingsService.Save();
        }

        _microphone.Dispose();
    }

    #region 调度

    private void SafeTick()
    {
        try
        {
            Tick();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "录音调度发生异常。");
        }
    }

    private void Tick()
    {
        var now = _timeService.GetCurrentLocalDateTime();
        var settings = _settingsService.Settings;

        List<RecordingWindow> windows;
        try
        {
            windows = GetWindows(now, settings);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "计算录音时间窗口失败。");
            windows = [];
        }

        var current = windows
            .Where(w => now >= w.Start && now < w.Stop)
            .OrderByDescending(w => w.Start)
            .FirstOrDefault();

        EnsureMicrophone(now, settings, current != null);

        var releaseMicrophone = false;
        lock (_gate)
        {
            MaybePrompt(windows, now, settings);

            // 试录到点结束。
            if (_testRecorder != null && now >= _testStopAt)
            {
                FinishTestRecording();
            }

            // 没有新采样时让电平自然回落。
            var level = Volatile.Read(ref _audioLevelPermille);
            if (level > 0)
            {
                Volatile.Write(ref _audioLevelPermille, level * 6 / 10);
            }

            // 写入失败后短暂退避，避免每秒重建一个注定失败的文件。
            var canStartSegment = now.Ticks >= Volatile.Read(ref _segmentRetryAtTicks);

            // 意外恢复：重启后若未到结束时间，继续录制。
            if (_session == null && _testRecorder == null && canStartSegment)
            {
                ResumePendingSessions(now);
            }

            if (_session != null)
            {
                // 计划时间到，或下一节课已经开始（提前结束上一份录音，正常保存）。
                var shouldStop = now >= _session.PlannedStop ||
                                 (current != null && current.LessonStart != _session.LessonStart);
                if (shouldStop)
                {
                    FinishSession();
                }
                else if (_liveRecorder == null && _microphone.IsCapturing && canStartSegment)
                {
                    // 麦克风或磁盘恢复后继续写入新片段。
                    if (BeginSegment(_session))
                        SetState(RecorderState.Recording, $"正在录制（恢复）：{_session.SubjectName}");
                }
            }

            if (_session == null && current != null && Volatile.Read(ref _pendingResumeCount) == 0 &&
                _testRecorder == null && canStartSegment)
            {
                var session = CreateSession(current, settings);
                _session = session;
                if (BeginSegment(session))
                {
                    SetState(RecorderState.Recording, $"正在录制：{session.SubjectName}");
                    _logger.LogInformation("开始录制「{Subject}」，计划结束时间 {Stop:HH:mm:ss}。",
                        session.SubjectName, session.PlannedStop);
                }
                else
                {
                    _session = null;
                }
            }

            _liveRecorder?.UpdateLimits(settings.MaxBufferSizeMb, settings.MaxBufferDurationSeconds);
            _liveRecorder?.FlushIfNeeded();
            _testRecorder?.UpdateLimits(settings.MaxBufferSizeMb, settings.MaxBufferDurationSeconds);
            _testRecorder?.FlushIfNeeded();

            // 不保持常开时，空闲（无课程、无试录、无待恢复片段）就释放麦克风。
            if (!settings.KeepMicrophoneOpen &&
                _session == null &&
                _testRecorder == null &&
                _liveRecorder == null &&
                Volatile.Read(ref _pendingResumeCount) == 0 &&
                _microphone.IsCapturing)
            {
                _microphone.SampleSink = null;
                releaseMicrophone = true;
                Volatile.Write(ref _audioLevelPermille, 0);
                SetState(RecorderState.Idle, "待机（麦克风已关闭）");
            }
        }

        // 释放设备会同步等待 NAudio 的采集线程退出，放到锁外执行，避免阻塞其他线程。
        if (releaseMicrophone)
            _microphone.StopCaptureWithoutWaiting();
    }

    private void EnsureMicrophone(DateTime now, RecorderSettings settings, bool windowActive)
    {
        if (_microphone.IsCapturing)
            return;

        // 另一个线程正在打开麦克风，等它结束后再判断，避免误报打开失败。
        if (_microphone.IsStarting)
            return;

        if (now.Ticks < Volatile.Read(ref _nextMicrophoneRetryTicks))
            return;

        // 未找到任何麦克风时不做自动探测，等待用户点击重试。
        if (!_microphone.IsAvailable)
        {
            SetState(RecorderState.Unavailable, "未找到可用麦克风");
            return;
        }

        // 进入录音窗口时就必须打开麦克风：会话要等采集开始后才能创建。
        var needed = settings.KeepMicrophoneOpen || windowActive || _session != null ||
                     Volatile.Read(ref _pendingResumeCount) > 0;
        if (!needed)
            return;

        if (_microphone.TryStartCapture(settings.MicrophoneDeviceId, out var error))
        {
            _microphone.SampleSink ??= OnSamples;
            if (_session == null && Volatile.Read(ref _pendingResumeCount) == 0)
            {
                SetState(RecorderState.Idle, "待机");
            }
        }
        else
        {
            Volatile.Write(ref _nextMicrophoneRetryTicks, now.AddSeconds(15).Ticks);
            SetState(RecorderState.Unavailable, $"麦克风打开失败，稍后重试：{error}");
            _logger.LogWarning("麦克风打开失败，15 秒后重试：{Error}", error);
        }
    }

    /// <summary>
    /// 立即重试麦克风（设置页「重试」按钮与刷新设备共用）。
    /// </summary>
    public void RetryMicrophone()
    {
        Volatile.Write(ref _nextMicrophoneRetryTicks, 0);
        _microphone.RefreshDevices();
        if (!_microphone.IsAvailable)
        {
            SetState(RecorderState.Unavailable, "未找到可用麦克风");
            return;
        }

        // 采集正在另一个线程上打开：等它结束后由调度器接管，不要再并发创建一套采集。
        if (_microphone.IsStarting)
            return;

        if (_microphone.IsCapturing)
        {
            // 空闲释放时清空过采样接收者，这里补回来，否则电平条会一直是 0。
            _microphone.SampleSink ??= OnSamples;
            return;
        }

        if (_microphone.TryStartCapture(_settingsService.Settings.MicrophoneDeviceId, out var error))
        {
            _microphone.SampleSink ??= OnSamples;
            SetState(RecorderState.Idle, "待机");
        }
        else
        {
            SetState(RecorderState.Unavailable, $"麦克风打开失败：{error}");
        }
    }

    /// <summary>
    /// 麦克风设备被更换后重新打开采集。
    /// </summary>
    public void RestartMicrophone()
    {
        _microphone.CaptureFailed -= OnCaptureFailed;
        _microphone.StopCapture();
        _microphone.CaptureFailed += OnCaptureFailed;
        Volatile.Write(ref _nextMicrophoneRetryTicks, 0);
        RetryMicrophone();
    }

    #endregion

    #region 会话生命周期

    private RecordingSession CreateSession(RecordingWindow window, RecorderSettings settings) => new()
    {
        SubjectName = window.SubjectName,
        LessonStart = window.LessonStart,
        PlannedStop = window.Stop,
        RecoveryMode = window.RecoveryMode,
        SegmentIndex = window.SegmentIndex,
        Quality = settings.Quality
    };

    private bool BeginSegment(RecordingSession session)
    {
        if (!_microphone.IsCapturing)
            return false;

        var settings = _settingsService.Settings;
        var outputPath = BuildOutputPath(session);

        try
        {
            _liveRecorder?.Dispose();
            _liveRecorder = new OpusRecordingStream(outputPath,
                CaptureSampleRate,
                RecorderSettings.GetBitrate(session.Quality),
                settings.MaxBufferSizeMb,
                settings.MaxBufferDurationSeconds,
                _logger);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "创建录音文件失败：{Path}", outputPath);
            TryDelete(outputPath);
            // 短时间内不再重试，避免每秒重复创建一个注定失败的文件（例如录音目录不可用）。
            Volatile.Write(ref _segmentRetryAtTicks,
                _timeService.GetCurrentLocalDateTime().AddSeconds(SegmentRetrySeconds).Ticks);
            SetState(RecorderState.Unavailable, "无法创建录音文件");
            return false;
        }

        session.OutputFilePath = outputPath;
        _microphone.SampleSink = OnSamples;
        Volatile.Write(ref _writeFaulted, 0);
        _store.Update(session);

        _logger.LogInformation("开始写入录音片段 #{Segment}：{Path}", session.SegmentIndex, outputPath);
        return true;
    }

    private void OnSamples(short[] samples, int count)
    {
        // 电平始终更新，方便在未录音时也能确认麦克风有信号。
        var peak = 0;
        for (var i = 0; i < count; i++)
        {
            var value = Math.Abs((int)samples[i]);
            if (value > peak)
                peak = value;
        }

        Volatile.Write(ref _audioLevelPermille, peak * 1000 / 32768);

        // 上一次写入已失败：丢弃采样，等待调度器在退避时间后重开片段。
        if (Volatile.Read(ref _writeFaulted) != 0)
            return;

        try
        {
            _liveRecorder?.Write(samples, count);
            _testRecorder?.Write(samples, count);
        }
        catch (Exception ex)
        {
            // 只在失败的第一帧记录一次，避免每个回调（约 20ms）都写一条日志。
            if (Interlocked.Exchange(ref _writeFaulted, 1) == 0)
                _logger.LogError(ex, "写入录音数据失败，{Seconds} 秒后重试。", SegmentRetrySeconds);

            lock (_gate)
            {
                if (_session != null)
                {
                    Volatile.Write(ref _segmentRetryAtTicks,
                        _timeService.GetCurrentLocalDateTime().AddSeconds(SegmentRetrySeconds).Ticks);
                    SuspendCurrentSegment();
                    SetState(RecorderState.Unavailable, "写入录音文件失败，稍后重试…");
                }
                else if (_testRecorder != null)
                {
                    // 试录没有恢复机制，直接收尾，由 FinishTestRecording 给出准确提示。
                    FinishTestRecording();
                }
            }
        }
    }

    /// <summary>
    /// 结束当前片段并按意外恢复规则转入 recovery 目录；会话保留，麦克风恢复后继续录制。
    /// </summary>
    private void SuspendCurrentSegment()
    {
        var recorder = _liveRecorder;
        _liveRecorder = null;
        var path = _session?.OutputFilePath ?? "";

        // 已经收尾过（例如写入失败与采集中断同时发生），避免重复递增片段编号。
        if (recorder == null && path.Length == 0)
            return;

        try
        {
            recorder?.Finish();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "结束中断的录音片段失败：{Path}", path);
        }

        if (_session == null)
            return;

        if (path.Length > 0 && !IsInRecoveryFolder(path))
            MoveSegmentToRecovery(_session, path);

        _session.RecoveryMode = true;
        _session.SegmentIndex = Math.Max(1, _session.SegmentIndex) + 1;
        _session.OutputFilePath = "";
        _store.Update(_session);
    }

    private void FinishSession()
    {
        var session = _session;
        if (session == null)
            return;

        _session = null;

        var recorder = _liveRecorder;
        _liveRecorder = null;

        var saved = false;
        var duration = TimeSpan.Zero;
        if (recorder != null)
        {
            duration = recorder.Duration;
            try
            {
                recorder.Finish();
                saved = true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "结束录音片段失败：{Path}", session.OutputFilePath);
            }
        }

        _store.Remove(session);

        if (saved && duration < TimeSpan.FromSeconds(0.5))
        {
            TryDelete(session.OutputFilePath);
            SetState(RecorderState.Idle, "录音时间过短，已丢弃");
        }
        else if (saved)
        {
            SetState(RecorderState.Idle, $"已保存：{Path.GetFileName(session.OutputFilePath)}");
            _logger.LogInformation("录音已保存：{Path}", session.OutputFilePath);
        }
        else if (session.RecoveryMode && session.SegmentIndex > 1)
        {
            // 片段在麦克风/磁盘中断时已经收尾并转入 recovery 目录，数据没有丢。
            SetState(RecorderState.Idle, "录音中断，片段已保存到 recovery 目录");
        }
        else
        {
            SetState(RecorderState.Idle, "录音结束，但收尾写入失败");
        }

        _ = Task.Run(Purge);
    }

    #region 试录

    /// <summary>
    /// 立即试录 <paramref name="duration"/>，用于在没有课时的情况下验证麦克风。
    /// </summary>
    public bool TryStartTestRecording(TimeSpan duration, out string? error)
    {
        error = null;

        lock (_gate)
        {
            if (_session != null)
            {
                error = "正在录制课程，无法试录。";
                return false;
            }

            if (_testRecorder != null)
            {
                error = "试录正在进行中。";
                return false;
            }

            if (Volatile.Read(ref _pendingResumeCount) > 0)
            {
                error = "有未完成的录音正在恢复，暂时无法试录。";
                return false;
            }

            if (!_microphone.IsAvailable)
            {
                error = "未找到可用麦克风。";
                return false;
            }

            if (!_microphone.IsCapturing &&
                !_microphone.TryStartCapture(_settingsService.Settings.MicrophoneDeviceId, out var startError))
            {
                error = startError ?? "无法打开麦克风。";
                return false;
            }

            var settings = _settingsService.Settings;
            var now = _timeService.GetCurrentLocalDateTime();
            var folder = Path.Combine(GetAudioRoot(), "test");
            var outputPath = EnsureUnique(Path.Combine(folder,
                $"试录-{DateTime.Now:yyyyMMdd-HHmmss}.{RecorderSettings.GetExtension()}"));

            try
            {
                _testRecorder = new OpusRecordingStream(outputPath,
                    CaptureSampleRate,
                    RecorderSettings.GetBitrate(settings.Quality),
                    settings.MaxBufferSizeMb,
                    settings.MaxBufferDurationSeconds,
                    _logger);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "创建试录文件失败：{Path}", outputPath);
                TryDelete(outputPath);
                error = "无法创建试录文件。";
                return false;
            }

            _testOutputPath = outputPath;
            _testStopAt = now.Add(duration);
            _microphone.SampleSink = OnSamples;
            Volatile.Write(ref _writeFaulted, 0);
            SetState(RecorderState.Recording, "正在试录…");
            _logger.LogInformation("开始试录 {Duration}。", duration);
            return true;
        }
    }

    private void FinishTestRecording()
    {
        var recorder = _testRecorder;
        if (recorder == null)
            return;

        _testRecorder = null;
        var outputPath = _testOutputPath;
        _testOutputPath = "";

        try
        {
            recorder.Finish();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "保存试录失败：{Path}", outputPath);
            SetState(RecorderState.Idle, "试录保存失败");
            return;
        }

        if (recorder.Duration < TimeSpan.FromSeconds(0.5))
        {
            TryDelete(outputPath);
            SetState(RecorderState.Idle, "试录时间过短，已丢弃");
            return;
        }

        SetState(RecorderState.Idle, $"试录已保存：{outputPath}");
        _logger.LogInformation("试录已保存：{Path}", outputPath);
        _ = Task.Run(Purge);
    }

    /// <summary>
    /// 获取当前录音目录的占用情况。
    /// </summary>
    public (long TotalBytes, int FileCount) GetStorageUsage()
    {
        return _storage.GetUsage(GetAudioRoot());
    }

    #endregion

    /// <summary>
    /// 把被中断的录音片段移动到 recovery 目录，避免和正常录音混在一起。
    /// </summary>
    private void MoveSegmentToRecovery(RecordingSession session, string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return;

            var info = new FileInfo(path);
            if (info.Length == 0)
            {
                info.Delete();
                return;
            }

            var folder = Path.Combine(GetAudioRoot(), "recovery");
            Directory.CreateDirectory(folder);
            var target = EnsureUnique(Path.Combine(folder,
                $"{session.LessonStart:yyyy-MM-dd}-{Sanitize(session.SubjectName)}-{session.LessonStart:HH_mm}-{session.SegmentIndex:00}.{RecorderSettings.GetExtension()}"));
            File.Move(path, target, true);
            _logger.LogWarning("中断的录音片段已保存到 {Path}", target);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "把中断的录音片段转入 recovery 目录失败，文件保留在 {Path}", path);
        }
    }

    private bool IsInRecoveryFolder(string path)
    {
        try
        {
            var folder = Path.GetFullPath(Path.Combine(GetAudioRoot(), "recovery"));
            var full = Path.GetFullPath(path);
            return full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void OnCaptureFailed(object? sender, Exception exception)
    {
        _logger.LogError(exception, "麦克风采集中断，稍后重试。");
        Volatile.Write(ref _nextMicrophoneRetryTicks,
            _timeService.GetCurrentLocalDateTime().AddSeconds(15).Ticks);

        lock (_gate)
        {
            if (_session == null)
            {
                SetState(RecorderState.Unavailable, "麦克风已断开，稍后重试…");
                return;
            }

            // 当前片段按意外恢复规则保存到 recovery 目录，麦克风恢复后继续录制。
            _microphone.SampleSink = null;
            SuspendCurrentSegment();

            SetState(RecorderState.Unavailable, "麦克风已断开，稍后重试…");
        }
    }

    #endregion

    #region 恢复

    private void RecoverPendingSessions()
    {
        var now = _timeService.GetCurrentLocalDateTime();
        foreach (var stored in _store.Sessions.ToList())
        {
            var session = stored;
            var path = session.OutputFilePath;

            if (!string.IsNullOrEmpty(path) && File.Exists(path) && !IsInRecoveryFolder(path))
            {
                _logger.LogWarning("发现未完成的录音片段「{Subject}」，正在转入 recovery 目录。", session.SubjectName);
                MoveSegmentToRecovery(session, path);
            }

            session.RecoveryMode = true;

            if (now < session.PlannedStop)
            {
                session.SegmentIndex = Math.Max(1, session.SegmentIndex) + 1;
                session.OutputFilePath = "";
                _store.Update(session);
                _pendingResumes.Add(session);
                _logger.LogWarning("「{Subject}」的录音尚未到结束时间，将在启动后继续录制。", session.SubjectName);
            }
            else
            {
                _store.Remove(session);
            }
        }

        UpdatePendingResumeCount();
    }

    /// <summary>
    /// 清理已过期、或启动第一条待恢复会话。调用方必须持有 <see cref="_gate"/>。
    /// </summary>
    private void ResumePendingSessions(DateTime now)
    {
        for (var i = _pendingResumes.Count - 1; i >= 0; i--)
        {
            var expired = _pendingResumes[i];
            if (now < expired.PlannedStop)
                continue;

            _pendingResumes.RemoveAt(i);
            _store.Remove(expired);
        }

        UpdatePendingResumeCount();

        if (_pendingResumes.Count == 0 || !_microphone.IsCapturing)
            return;

        var resume = _pendingResumes[0];
        _pendingResumes.RemoveAt(0);
        UpdatePendingResumeCount();

        _session = resume;
        if (BeginSegment(resume))
        {
            SetState(RecorderState.Recording, $"正在录制（恢复）：{resume.SubjectName}");
        }
        else
        {
            _session = null;
            _pendingResumes.Insert(0, resume);
            UpdatePendingResumeCount();
        }
    }

    private void UpdatePendingResumeCount() => Volatile.Write(ref _pendingResumeCount, _pendingResumes.Count);

    #endregion

    #region 时间窗口与路径

    /// <summary>
    /// 获取当天的课表（用于设置页估算课时长度等）。
    /// </summary>
    public ClassIsland.Shared.Models.Profile.ClassPlan? GetPlanForToday()
    {
        var now = _timeService.GetCurrentLocalDateTime();
        return _lessonsService.CurrentClassPlan ?? _lessonsService.GetClassPlanByDate(now, out _);
    }

    private List<RecordingWindow> GetWindows(DateTime now, RecorderSettings settings)
    {
        List<RecordingWindow> windows = [];

#if DEBUG
        if (TryGetTestWindow(now, settings, out var testWindow))
        {
            return [testWindow];
        }
#endif

        if (settings.SelectedSubjectIds.Count == 0 || string.IsNullOrWhiteSpace(settings.AudioRoot))
            return windows;

        var plan = _lessonsService.CurrentClassPlan ?? _lessonsService.GetClassPlanByDate(now, out _);
        if (plan == null)
            return windows;

        var subjects = _profileService.Profile?.Subjects;

        foreach (var classInfo in plan.Classes)
        {
            if (!classInfo.IsEnabled)
                continue;
            if (!settings.SelectedSubjectIds.Contains(classInfo.SubjectId))
                continue;

            var item = classInfo.CurrentTimeLayoutItem;
            if (item == null || item.StartTime == TimeSpan.Zero || item.EndTime <= item.StartTime)
                continue;

            var lessonStart = now.Date + item.StartTime;
            var lessonEnd = now.Date + item.EndTime;
            var start = lessonStart.AddMinutes(-settings.AdvanceMinutes);
            var stop = lessonEnd.AddMinutes(settings.DelayMinutes);

            var name = "未命名课程";
            if (subjects != null && subjects.TryGetValue(classInfo.SubjectId, out var subject) &&
                !string.IsNullOrWhiteSpace(subject.Name))
            {
                name = subject.Name;
            }

            windows.Add(new RecordingWindow(name, lessonStart, start, stop));
        }

        return windows
            .GroupBy(w => w.Key)
            .Select(g => g.First())
            .ToList();
    }

#if DEBUG
    /// <summary>
    /// 测试用：通过环境变量 <c>CLASSISLAND_CLASSRECORDER_TEST_WINDOW="HH:mm-HH:mm|课程名"</c>
    /// 注入一个录音窗口，便于在没有课表数据的环境中验证完整录音流程。
    /// </summary>
    private static bool TryGetTestWindow(DateTime now, RecorderSettings settings, out RecordingWindow window)
    {
        window = null!;

        var raw = Environment.GetEnvironmentVariable("CLASSISLAND_CLASSRECORDER_TEST_WINDOW");
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var segments = raw.Split('|');
        var times = segments[0].Split('-');
        if (times.Length != 2 ||
            !TimeSpan.TryParse(times[0], out var start) ||
            !TimeSpan.TryParse(times[1], out var end))
        {
            return false;
        }

        var name = segments.Length > 1 && !string.IsNullOrWhiteSpace(segments[1]) ? segments[1] : "测试课程";
        var lessonStart = now.Date + start;
        var lessonEnd = now.Date + end;

        window = new RecordingWindow(name, lessonStart,
            lessonStart.AddMinutes(-settings.AdvanceMinutes),
            lessonEnd.AddMinutes(settings.DelayMinutes));
        return true;
    }
#endif

    private void MaybePrompt(List<RecordingWindow> windows, DateTime now, RecorderSettings settings)
    {
        if (!settings.PromptBeforeRecording)
            return;

        var upcoming = windows
            .Where(w => now >= w.Start.AddSeconds(-PromptLeadSeconds) && now < w.Start)
            .OrderBy(w => w.Start)
            .FirstOrDefault();

        if (upcoming == null || _lastPromptKey == upcoming.Key)
            return;

        _lastPromptKey = upcoming.Key;
        var seconds = Math.Max(0, (int)Math.Ceiling((upcoming.Start - now).TotalSeconds));

        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                new RecordingPromptWindow(upcoming.SubjectName, seconds).Show();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "显示开始录制提示失败。");
            }
        });
    }

    public string GetAudioRoot()
    {
        var root = _settingsService.Settings.AudioRoot;
        return string.IsNullOrWhiteSpace(root) ? RecorderSettings.DefaultAudioRoot : root;
    }

    private string BuildOutputPath(RecordingSession session)
    {
        var root = GetAudioRoot();
        var extension = RecorderSettings.GetExtension();
        var subject = Sanitize(session.SubjectName);

        string path;
        if (session.RecoveryMode)
        {
            var folder = Path.Combine(root, "recovery");
            path = Path.Combine(folder,
                $"{session.LessonStart:yyyy-MM-dd}-{subject}-{session.LessonStart:HH_mm}-{session.SegmentIndex:00}.{extension}");
        }
        else
        {
            var folder = Path.Combine(root,
                session.LessonStart.ToString("yyyy"),
                session.LessonStart.ToString("MM"),
                session.LessonStart.ToString("dd"));
            path = Path.Combine(folder, $"{subject}-{session.LessonStart:HH_mm}.{extension}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return EnsureUnique(path);
    }

    private static string EnsureUnique(string path)
    {
        if (!File.Exists(path))
            return path;

        var directory = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);

        for (var index = 2; index < 1000; index++)
        {
            var candidate = Path.Combine(directory, $"{name}-{index}{extension}");
            if (!File.Exists(candidate))
                return candidate;
        }

        return Path.Combine(directory, $"{name}-{DateTime.Now:HHmmss}{extension}");
    }

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var result = new string(chars).Trim();
        return string.IsNullOrWhiteSpace(result) ? "未命名课程" : result;
    }

    private void Purge()
    {
        try
        {
            var settings = _settingsService.Settings;
            _storage.Purge(GetAudioRoot(), (long)settings.MaxTotalSizeMb * 1024 * 1024, _logger,
                _liveRecorder?.FilePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "滚动存储清理失败。");
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "删除文件 {Path} 失败。", path);
        }
    }

    #endregion

    private void SetState(RecorderState state, string message)
    {
        if (_state == state && _statusMessage == message)
            return;

        _state = state;
        _statusMessage = message;
        RaiseStateChanged();
    }

    private void RaiseStateChanged()
    {
        try
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "更新录音器状态时发生异常。");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Shutdown();
    }
}

