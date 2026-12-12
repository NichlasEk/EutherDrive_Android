using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Key = Avalonia.Input.Key;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using EutherDrive.Rendering;
using EutherDrive.Core;
using EutherDrive.Core.Arcade;
using EutherDrive.Core.Arcade.Cps1;
using EutherDrive.Core.Arcade.DataEast.Boogwing;
using EutherDrive.Core.Arcade.DataEast.Hshavoc;
using EutherDrive.Core.Arcade.Igs;
using EutherDrive.Core.Arcade.Snk;
using EutherDrive.Core.Arcade.Taito;
using EutherDrive.Core.Arcade.Toaplan;
using EutherDrive.Core.MdTracerCore;
using EutherDrive.Core.SegaCd;
using EutherDrive.Platforms.DataEast.Deco32;
using EutherDrive.UI.Audio;
using EutherDrive.Audio;
using EutherDrive.Core.Savestates;
using EutherDrive.UI.Ambient;
using EutherDrive.UI.Effects;
using EutherDrive.UI.Offworld;
using EutherDrive.UI.Savestates;
using EutherDrive.UI.Skins;
using Tomlyn;
using SdlApi = Silk.NET.SDL.Sdl;
using GameControllerAxis = Silk.NET.SDL.GameControllerAxis;
using GameControllerButton = Silk.NET.SDL.GameControllerButton;

namespace EutherDrive.UI;

public partial class MainWindow : Window
{
    private const double BatsugunPresentationAspect = 0.67;

    private enum BackdropDecorMode
    {
        None,
        Swedish,
        Jungle
    }

    private enum TateRotation
    {
        Off,
        Clockwise,
        CounterClockwise
    }

    private IEmulatorCore? _core;
    private readonly object _coreAudioLock = new();
    private readonly SavestateService _savestateService;
    private readonly SavestateViewModel _savestateViewModel;
    private readonly EffectManager _effectManager = new();
    private readonly AmbientMusicController _ambientMusicController;
    private readonly MachineRoomMiniPlayerController _machineRoomMiniPlayerController;
    private readonly OffworldMonitorViewModel _offworldMonitorViewModel;
    private Bitmap? _ambientMusicCoverBitmap;
    private bool _machineRoomMediaOnMainScreen;
    private bool _machineRoomHasVideoFrame;
    private byte[]? _machineRoomLastVideoFrame;
    private int _machineRoomLastVideoWidth;
    private int _machineRoomLastVideoHeight;
    private int _machineRoomLastVideoStride;
    private FrameBlitOptions _machineRoomLastVideoOptions = new(SharpPixels: false);
    private WriteableBitmapRenderSurface? _machineRoomMiniMediaSurface;
    private WriteableBitmapRenderSurface? _machineRoomBigMediaSurface;
    private WriteableBitmapRenderSurface? _machineRoomMiniEmulatorSurface;
    private readonly DispatcherTimer _deckMonitorTimer;
    private readonly DispatcherTimer _machineRoomSeekTimer;
    private readonly DispatcherTimer _machineRoomSeekCommitTimer;
    private readonly Stopwatch _deckMonitorSessionStopwatch = Stopwatch.StartNew();
    private long _deckMonitorLastRefreshMs;

    private IGameRenderSurface? _renderSurface;

    private SdlApi? _sdl;
    private IntPtr _activeGamepad1 = IntPtr.Zero;
    private IntPtr _activeGamepad2 = IntPtr.Zero;
    private bool _sdlInputInitialized;
    private long _lastGamepadScanTicks;
    private readonly HashSet<GamepadButton> _gamepad1ButtonsDown = new();
    private readonly HashSet<GamepadButton> _gamepad1ButtonsDownPrev = new();
    private readonly HashSet<GamepadButton> _gamepad2ButtonsDown = new();
    private readonly HashSet<GamepadButton> _gamepad2ButtonsDownPrev = new();
    private int _lastGamepad1ButtonPressed = (int)GamepadButton.None;
    private int _lastGamepad2ButtonPressed = (int)GamepadButton.None;
    private readonly object _gamepadStateLock = new();

    private static readonly GamepadButton[] s_gamepadButtonsToPoll =
    {
        GamepadButton.A,
        GamepadButton.B,
        GamepadButton.X,
        GamepadButton.Y,
        GamepadButton.LeftShoulder,
        GamepadButton.RightShoulder,
        GamepadButton.LeftTrigger,
        GamepadButton.RightTrigger,
        GamepadButton.Back,
        GamepadButton.Start,
        GamepadButton.LeftThumb,
        GamepadButton.RightThumb,
        GamepadButton.DPadUp,
        GamepadButton.DPadDown,
        GamepadButton.DPadLeft,
        GamepadButton.DPadRight
    };

    private static readonly string[] s_defaultSportTitleKeywords =
    {
        "fifa",
        "nhl",
        "nba",
        "nfl",
        "mlb",
        "madden",
        "pga",
        "ufc",
        "wwe",
        "boxing",
        "soccer",
        "football",
        "baseball",
        "basketball",
        "hockey",
        "golf",
        "tennis",
        "olympic",
        "olympics",
        "sports",
        "sport"
    };

    private static readonly Dictionary<GamepadButton, GameControllerButton> sdlButtonMap = new()
    {
        [GamepadButton.A] = GameControllerButton.A,
        [GamepadButton.B] = GameControllerButton.B,
        [GamepadButton.X] = GameControllerButton.X,
        [GamepadButton.Y] = GameControllerButton.Y,
        [GamepadButton.LeftShoulder] = GameControllerButton.Leftshoulder,
        [GamepadButton.RightShoulder] = GameControllerButton.Rightshoulder,
        [GamepadButton.Back] = GameControllerButton.Back,
        [GamepadButton.Start] = GameControllerButton.Start,
        [GamepadButton.LeftThumb] = GameControllerButton.Leftstick,
        [GamepadButton.RightThumb] = GameControllerButton.Rightstick,
        [GamepadButton.DPadUp] = GameControllerButton.DpadUp,
        [GamepadButton.DPadDown] = GameControllerButton.DpadDown,
        [GamepadButton.DPadLeft] = GameControllerButton.DpadLeft,
        [GamepadButton.DPadRight] = GameControllerButton.DpadRight
    };

    private readonly DispatcherTimer _timer;
    private DispatcherTimer? _audioDebugTimer;
    private bool _audioDebugEnabled;
    private bool _pad2MirrorEnabled;
    private bool _inputTraceEnabled;
    private bool _sharpPixelsEnabled = true;
    private bool _advancedPixelFilterEnabled;
    private bool _crtScanlinesEnabled;
    private int _crtScanlineStrengthPercent = DefaultCrtScanlineStrengthPercent;
    private bool _uiEffectsEnabled = true;
    private bool _bootDisintegrateEnabled = true;
    private double _bootDisintegrateIntensity = 0.9;
    private double _bootDisintegrateFragmentSize = 0.7;
    private string _romStartEffect = "boot_disintegrate";
    private bool _updatingCrtScanlineUi;
    private RenderBackendMode _renderBackendMode = GetDefaultRenderBackendMode();
    private bool _updatingRenderBackendUi;
    private bool _updatingMachineRoomSeekUi;
    private double _pendingMachineRoomSeekSeconds;
    private string? _renderBackendFallbackReason;
    private readonly Stopwatch _fpsSw = Stopwatch.StartNew();
    private N64Adapter? _n64MeterCore;
    private int _n64MeterGeneration;
    private long _n64MeterTicks;
    private long _n64MeterTasks;
    private double _n64GraphicsTasksPerSecond;
    private readonly Stopwatch _earlyMagentaTimer = new();
    private readonly PsxInterlaceReconstructor _psxInterlaceReconstructor = new();
    private bool _earlyMagentaReported;
    private int _frames;
    private double _uiPresentTimerTargetFps = -1;
    private long _lastStatusUpdateMs;
    private string _lastStatusKeys = string.Empty;
    private long _lastStatusFrame = long.MinValue;
    private long _presentedFrames;
    private static readonly bool FrameBufferTraceEnabled =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_FB_TRACE") == "1";
    private static readonly bool SkipUiBlitEnabled =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_SKIP_UI_BLIT") == "1";
    private readonly Action _presentOnUiAction;
    private readonly LatestPresentationRequest<IEmulatorCore> _presentRequests = new();
    private readonly PublishedFrameBuffer _publishedDariusFrame = new();
    private byte[] _glSwapPresentBuffer = Array.Empty<byte>();
    private byte[] _presentSnapshotBuffer = Array.Empty<byte>();
    private TateRotation _tateRotation = TateRotation.Off;
    private byte[] _tateFrameBuffer = Array.Empty<byte>();

    private string? _romPath;
    private string? _romLibraryPath;
    private const string MoomesaQuickStartPath = "/home/nichlas/roms/MAME/Moomesa/moomesa.zip";
    private const string MoomesaMcsDriverName = "moomesa";
    private int _romPickerSortIndex;
    private int _romPickerStarsFilterIndex;
    private string? _pceBiosPath;
    private string? _gbaBiosPath;
    private string? _psxBiosPath;
    private string? _neoGeoBiosPath;
    private string? _pgmBiosPath;
    private string? _psxSbiPath;
    private readonly List<string> _recentRomPaths = new();
    private bool _recentRomUpdating;
    private readonly Dictionary<string, string> _snesSpecialRomPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _romPsxSbiPaths = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SnesSpecialRomDefinition[] s_snesSpecialRomDefinitions =
    [
        new("DSP1", "DSP1", "EUTHERDRIVE_DSP1_ROM"),
        new("DSP2", "DSP2", "EUTHERDRIVE_DSP2_ROM"),
        new("DSP3", "DSP3", "EUTHERDRIVE_DSP3_ROM"),
        new("DSP4", "DSP4", "EUTHERDRIVE_DSP4_ROM"),
        new("ST010", "ST010", "EUTHERDRIVE_ST010_ROM"),
        new("ST011", "ST011", "EUTHERDRIVE_ST011_ROM"),
        new("ST018", "ST018", "EUTHERDRIVE_ST018_ROM",
            "Combined ST018 .bin/.rom is preferred here; automatic lookup still supports repo-local split st018.program.rom + st018.data.rom.")
    ];

    // Input “håll nere”
    private readonly HashSet<Key> _keysDown = new();
    private readonly HashSet<PhysicalKey> _physicalKeysDown = new();
    private InputMappingSettings _inputMappings = new InputMappingSettings();
    private IAudioSink? _audioOutput;
    private AudioEngine? _audioEngine;
    private IAudioSink? _audioEngineSink;
    private bool _snesAudioFillEnabled = true;
    private readonly object _snesAudioLock = new();
    private short[] _snesAudioRing = Array.Empty<short>();
    private int _snesAudioRead;
    private int _snesAudioWrite;
    private int _snesAudioCount;
    private short[] _snesAudioTemp = Array.Empty<short>();
    private bool _audioEnabled = true;
    private bool _audioFormatMismatchLogged;
    private static readonly int AudioSampleRate = ParseAudioSampleRate();
    private const int AudioChannels = 2;
    private const int AudioBufferChunkFrames = 256;
    private static readonly double AudioCyclesScale = GetAudioCyclesScale();
    private static readonly double SystemCyclesScale = GetSystemCyclesScale();
    private static readonly bool TraceAudioCycles =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_TRACE_AUDIO_CYCLES") == "1";
    private static readonly bool AudioEnvEnabled = Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO") == "1";
    private static readonly bool AudioTimedEnvEnabled = Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_TIMED") != "0";
    private static readonly bool YmEnvEnabled = Environment.GetEnvironmentVariable("EUTHERDRIVE_YM") == "1";
    private static readonly bool AudioStatsEnabled =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_TRACE_AUDIO_STATS") == "1";
    private static readonly bool AudioRawTiming =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_RAW_TIMING") == "1";
    private static readonly string? AudioSinkEnv =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_SINK");
    private static readonly bool TraceConsoleEnabled =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_TRACE_CONSOLE") != "0" && !AudioRawTiming;
    private static readonly bool TraceAudioLevel =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_TRACE_AUDLVL") == "1";
    private static readonly bool TracePerf =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_TRACE_PERF") == "1";
    private static readonly bool TraceAudioQueue =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_TRACE_AUDIO_QUEUE") == "1";
    private static readonly bool AudioCatchupEnabled =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_CATCHUP") != "0" && !AudioRawTiming;
    private static readonly bool AudioPullEnabled =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_PULL") == "1" && !AudioRawTiming;
    private static readonly bool AudioClockFrame =
        !string.Equals(Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_CLOCK"), "cycles", StringComparison.OrdinalIgnoreCase);
    private static readonly bool TraceAudioPull =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_TRACE_AUDIO_PULL") == "1";
    private static readonly bool AudioPllEnabled =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_PLL") == "1" && !AudioRawTiming;
    private static readonly bool AudioStartupPrimeUncapped =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_STARTUP_PRIME_UNCAPPED") == "1";
    private const int AudioMaxFramesPerTick = 4096;
    private static readonly int AudioTargetBufferedFrames = GetAudioTargetBufferedFrames();
    private static readonly int AudioMaxCatchupFramesPerTick = GetAudioMaxCatchupFramesPerTick();
    private static readonly double AudioPllMax = GetAudioPllMax();
    private static readonly int AudioEngineBufferFrames = GetAudioEngineBufferFrames();
    private static readonly int AudioEngineBatchFrames = GetAudioEngineBatchFrames();
    private static readonly int AudioPullMaxFrames = GetAudioPullMaxFrames();
    private static readonly int AudioTimedMaxFrames = GetAudioTimedMaxFrames();
    private static readonly bool TraceUiFrame = IsEnvEnabled("EUTHERDRIVE_TRACE_UI_FRAME");
    private static readonly bool TraceUiRender = IsEnvEnabled("EUTHERDRIVE_TRACE_UI_RENDER");
    private static readonly bool TraceUiPresent = IsEnvEnabled("EUTHERDRIVE_TRACE_UI_PRESENT");
    private static readonly bool TraceUiAudio = IsEnvEnabled("EUTHERDRIVE_TRACE_UI_AUDIO");
    private static readonly bool TraceUiProfile = IsEnvEnabled("EUTHERDRIVE_UI_PROFILE");
    private static readonly bool SkipDuplicateFrames = !IsEnvEnabled("EUTHERDRIVE_DISABLE_SKIP_DUP_FRAMES");
    private static readonly bool TraceSysCycles = IsEnvEnabled("EUTHERDRIVE_TRACE_SYS_CYCLES");
    private static readonly bool Pad2MirrorDefault =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_PAD2_MIRROR") == "1";
    private static readonly bool TracePadUiDefault =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_TRACE_PAD_UI") == "1";
    private static readonly bool TracePadMapping =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_TRACE_PAD_MAPPING") == "1";
    private static readonly bool TracePadRaw =
        Environment.GetEnvironmentVariable("EUTHERDRIVE_TRACE_PAD_RAW") == "1";
    private static readonly bool AudioOutPllEnabledEnv = Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_OUT_PLL") == "1";
    private static readonly bool AudioTimedDrainEnabledEnv = Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_TIMED_DRAIN") == "1";
    private TextWriter? _originalConsoleOut;
    private StreamWriter? _romLogWriter;
    private bool _toneTestRunning;
    private bool _psgBlipRunning;
    private bool _audioTimedEnabled;
    private bool _ymResampleLinear;
    private double _z80CyclesMult = 1.0;
    private bool _speedLockEnabled = true;
    private bool _renderSkipEnabled;
    private int _renderSkipCounter;
    private bool _smsOverscanEnabled;
    private bool _psxAnalogControllerEnabled;
    private bool _psxFastLoadEnabled;
    private bool _psxSuperFastBootEnabled;
    private double _speedScale = 1.0;
    private long _emuFpsLastTicks;
    private int _emuFpsFrames;
    private double _emuActualFps;
    private long _emuCapacityTicks;
    private int _emuCapacityFrames;
    private double _emuCapacityFps;
    private long _sysCycleLastLogTicks;
    private long _sysCycleLastValue;
    private long _speedLockLastTicks;
    private static readonly bool TraceSpeedLock =
        string.Equals(Environment.GetEnvironmentVariable("EUTHERDRIVE_TRACE_SPEEDLOCK"), "1", StringComparison.Ordinal);
    private static readonly bool TraceSpeedLockErr =
        string.Equals(Environment.GetEnvironmentVariable("EUTHERDRIVE_SPEEDLOCK_LOG"), "1", StringComparison.Ordinal);
    private static readonly bool AllowUnsafeZ80CyclesMult =
        string.Equals(Environment.GetEnvironmentVariable("EUTHERDRIVE_ALLOW_Z80_CYCLES_MULT"), "1", StringComparison.Ordinal);
    private long _audioDebugLastTicks;
    private double _audioDebugLastRatio;
    private long _audioDebugLastDeltaCycles;
    private string _audioDebugLastText = string.Empty;
    private long _audioDebugCycleLastTicks;
    private long _audioDebugStatsLastTicks;
    private long _audioDebugLastProduced;
    private long _audioDebugLastConsumed;
    private long _audioDebugLastDropped;
    private long _audioDebugLastUnderrunEvents;
    private long _audioDebugLastUnderrunFrames;
    private const int AutoFireRateMin = 5;
    private const int AutoFireRateMax = 30;
    private const int AutoFireRateDefault = 12;
    private const int AutoFireButtonsPerRow = 3;
    private const int AutoFireBitA = 1 << 0;
    private const int AutoFireBitB = 1 << 1;
    private const int AutoFireBitC = 1 << 2;
    private const int AutoFireBitX = 1 << 3;
    private const int AutoFireBitY = 1 << 4;
    private const int AutoFireBitZ = 1 << 5;
    private static readonly AutoFireButtonDefinition[] s_autoFireMdThreeButtonButtons =
    [
        new("A", "A"),
        new("B", "B"),
        new("C", "C")
    ];
    private static readonly AutoFireButtonDefinition[] s_autoFireMdSixButtonButtons =
    [
        new("X", "X"),
        new("Y", "Y"),
        new("Z", "Z"),
        new("A", "A"),
        new("B", "B"),
        new("C", "C")
    ];
    private static readonly AutoFireButtonDefinition[] s_autoFireArcadeButtons =
    [
        new("A", "1"),
        new("B", "2"),
        new("C", "3"),
        new("X", "4"),
        new("Y", "5"),
        new("Z", "6")
    ];
    private static readonly AutoFireButtonDefinition[] s_autoFireSnesButtons =
    [
        new("Y", "Y"),
        new("X", "X"),
        new("L", "Z"),
        new("R", "C"),
        new("B", "B"),
        new("A", "A")
    ];
    private static readonly AutoFireButtonDefinition[] s_autoFireTwoButtonButtons =
    [
        new("A", "A"),
        new("B", "B")
    ];
    private sealed record InputActionDefinition(string Action, string Display, string? Symbol = null, string? SymbolColor = null);
    private static readonly InputActionDefinition[] s_arcadeActionDefinitions =
    [
        new("Up", "Up"),
        new("Down", "Down"),
        new("Left", "Left"),
        new("Right", "Right"),
        new("A", "Button 1"),
        new("B", "Button 2"),
        new("C", "Button 3"),
        new("X", "Button 4"),
        new("Y", "Button 5"),
        new("Z", "Button 6"),
        new("Start", "P1 Start"),
        new("Coin", "Coin")
    ];
    private static readonly InputActionDefinition[] s_psxActionDefinitions =
    [
        new("Up", "Up"),
        new("Down", "Down"),
        new("Left", "Left"),
        new("Right", "Right"),
        new("B", "Circle", "\u25CB", "#E25555"),
        new("A", "Cross", "\u00D7", "#5BA7FF"),
        new("X", "Triangle", "\u25B3", "#65C96B"),
        new("C", "Square", "\u25A1", "#F08EC7"),
        new("Y", "L1"),
        new("L2", "L2"),
        new("Z", "R1"),
        new("R2", "R2"),
        new("Start", "Start"),
        new("Mode", "Select")
    ];
    private int _autoFireRateHz = AutoFireRateDefault;
    private int _autoFireMask;
    private readonly Dictionary<string, HashSet<string>> _autoFireSelectionsByProfile = new(StringComparer.Ordinal);
    private readonly List<ToggleButton> _autoFireButtons = new();
    private string _activeAutoFireProfileId = "md-3";
    private bool _updatingAutoFireUi;
    private long _audioLastTicks;
    private double _audioFrameAccumulator;
    private double _audioDrivenAccumulator;
    private long _audioLastSystemCycles;
    private long _audioCycleLogLastTicks;
    private long _audioLastDropLogTicks;
    private long _audioQueueLogLastTicks;
    private bool _audioPullMode;
    private short[] _audioPullBuffer = Array.Empty<short>();
    private short[] _audioPullOutBuffer = Array.Empty<short>();
    private int _audioPullBufferedSamples;
    private long _audioPullLogLastTicks;
    private volatile bool _audioPullReady;
    private long _audioPullLastFrameCounter = -1;
    private long _audioPullLastFrameCounterTicks;
    private int _masterVolumePercent = DefaultMasterVolumePercent;
    private bool _masterVolumeX2Override;
    private int _machineRoomMusicVolumePercent = DefaultMachineRoomMusicVolumePercent;
    private int _psgMixPercent = DefaultPsgMixPercent;
    private int _ymMixPercent = DefaultYmMixPercent;
    private int _noiseMixPercent = DefaultNoiseMixPercent;
    private ConsoleRegion _regionOverride = ConsoleRegion.Auto;
    private ConsoleRegion _defaultRegionOverride = ConsoleRegion.Auto;
    private ConsoleRegion _romRegionHint = ConsoleRegion.Auto;
    private string? _machineRoomMp3FolderPath;
    private FrameRateMode _frameRateMode = FrameRateMode.Auto;
    private PsxVideoStandardMode _psxVideoStandardMode = PsxVideoStandardMode.Auto;
    private readonly Dictionary<string, ConsoleRegion> _romRegionOverrides = new(StringComparer.OrdinalIgnoreCase);
    private string? _romRegionKey;
    private string? _romPsxSbiKey;
    private readonly Dictionary<string, bool> _romSegaCdRamCartOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _romSegaCdLoadCdToRamOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _romSegaCdForceNoDiscOverrides = new(StringComparer.OrdinalIgnoreCase);
    private string? _romSegaCdKey;
    private bool _segaCdRamCartEnabled;
    private bool _segaCdLoadCdToRam;
    private bool _segaCdForceNoDisc;
    private bool _segaCdOptionsUiUpdating;
    private bool _regionOverrideUpdating;
    private bool _frameRateUpdating;
    private bool _psxVideoStandardUpdating;
    private bool _allowDangerousSportTitles;
    private List<string> _sportTitleKeywords = new(s_defaultSportTitleKeywords);
    private readonly HashSet<string> _trustedSportTitleExceptions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TitleStatsEntry> _titleStats = new(StringComparer.OrdinalIgnoreCase);
    private string? _activeTitleStatsKey;
    private DateTime _activeTitleStatsStartedUtc;
    private const string SettingsFileName = RenderBackendConfig.SettingsFileName;
    private const string TitleStatsFileName = "eutherdrive_title_stats.toml";
    private const string TrustedSportExceptionsFileName = "trusted_exceptions.toml";
    private const string LegacyJsonSettingsFileName = "eutherdrive_settings.json";
    private const string LegacyRegionSettingsFileName = "eutherdrive_region.txt";
    private const string LegacyLastRomPathFileName = "eutherdrive_last_rom.txt";
    private const int DefaultMasterVolumePercent = 50;
    private const int DefaultMachineRoomMusicVolumePercent = 60;
    private const int DefaultPsgMixPercent = 100;
    private const int DefaultYmMixPercent = 100;
    private const int DefaultNoiseMixPercent = 100;
    private const int DefaultCpuCyclesPerLine = 488;
    private const int DefaultCrtScanlineStrengthPercent = 22;
    private const double CrtPowerIntroMinScale = 0.01;
    private const double CrtPowerIntroBlackoutDurationMs = 90.0;
    private const double CrtPowerIntroHorizontalDurationMs = 150.0;
    private const double CrtPowerIntroVerticalDurationMs = 210.0;
    private const double CrtPowerIntroTotalDurationMs =
        CrtPowerIntroBlackoutDurationMs + CrtPowerIntroHorizontalDurationMs + CrtPowerIntroVerticalDurationMs;
    private readonly ScaleTransform _screenContentScaleTransform = new(1.0, 1.0);
    private readonly ScaleTransform _crtPowerIntroFlashScaleTransform = new(1.0, 1.0);
    private DispatcherTimer? _crtPowerIntroTimer;
    private bool _crtPowerIntroEnabled = true;
    private bool _crtPowerIntroPending;
    private bool _crtPowerIntroRunning;
    private long _crtPowerIntroStartTicks;

    // UI heartbeat
    private readonly bool _heartbeatEnabled = Environment.GetEnvironmentVariable("EUTHERDRIVE_UI_HEARTBEAT") == "1";
    private DispatcherTimer? _heartbeatTimer;
    private int _heartbeatTicks;
    private int _tickTraceCount;
    private readonly bool _tickTraceEnabled = Environment.GetEnvironmentVariable("EUTHERDRIVE_TRACE_TICK") == "1";
    private bool _heartbeatState;
    private Thread? _emuThread;
    private volatile bool _emuRunning;
    private int _emuLoopGeneration;
    private int _startGeneration;
    private double _emuTargetFps = 60.0;
    private int _padTypeRaw = (int)PadType.ThreeButton;
    private int _coinPulseFrames;
    private bool _arcadeCoinHeldLastFrame;
    private WindowState _prevWindowState = WindowState.Normal;
    private DispatcherTimer? _cursorHideTimer;
    private bool _cursorHidden;
    private Point _lastMousePosition;
    private readonly object _mouseCaptureStateLock = new();
    private volatile bool _mouseCaptureEnabled;
    private bool _mouseCaptureActive;
    private IPointer? _mouseCapturePointer;
    private Point _mouseCaptureLastPosition;
    private double _mousePadAccumX;
    private double _mousePadAccumY;
    private bool _mousePadPrimaryDown;
    private bool _mousePadSecondaryDown;
    private double _mouseCaptureSensitivity = DefaultMouseCaptureSensitivity;
    private const double DefaultUiScale = 1.0;
    private const double HighDensityUiScale = 1.35;
    private const double UltraDensityUiScale = 1.5;
    private const int HighDensityWidthThreshold = 3840;
    private const int HighDensityHeightThreshold = 2160;
    private const int UltraDensityWidthThreshold = 5120;
    private const int UltraDensityHeightThreshold = 2880;
    private const double DefaultMouseCaptureSensitivity = 1.0;
    private const double MinMouseCaptureSensitivity = 0.25;
    private const double MaxMouseCaptureSensitivity = 4.0;
    private const string AmbientMusicCacheDirectoryName = ".ambient-music-cache";
    private const string MachineRoomCoverCacheDirectoryName = ".machine-room-cover-cache";
    private double _uiScale = DefaultUiScale;

    public MainWindow()
        : this(null, null)
    {
    }

    internal MainWindow(string? romPath, OffworldMonitorViewModel? offworldMonitorViewModel)
    {
        InitializeComponent();
        SkinManager.Instance.SkinChanged += OnSkinChanged;
        if (ScreenContentRoot != null)
            ScreenContentRoot.RenderTransform = _screenContentScaleTransform;
        if (CrtPowerIntroFlash != null)
            CrtPowerIntroFlash.RenderTransform = _crtPowerIntroFlashScaleTransform;
        ResetCrtPowerIntroVisualState(showSplash: true, revealContent: false);

        ApplyConsoleSilence();
        HookInput();
        HookMouseMovement();
        HookPsxMouseCapture();
        Opened += (_, _) => UpdateUiScaleForCurrentScreen();
        PositionChanged += (_, _) => UpdateUiScaleForCurrentScreen();
        ScalingChanged += (_, _) => UpdateUiScaleForCurrentScreen();
        Deactivated += (_, _) => DeactivateMouseCapture(updateStatus: false);
        if (Screens != null)
            Screens.Changed += (_, _) => UpdateUiScaleForCurrentScreen();

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                LogException(ex, "UnhandledException");
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogException(e.Exception, "UnobservedTaskException");
            e.SetObserved();
        };

        _savestateService = new SavestateService();
        _savestateViewModel = new SavestateViewModel(
            _savestateService,
            () => _core as ISavestateCapable,
            PauseEmulation,
            ResumeEmulation,
            SetStatus);
        if (SavestatePanel != null)
            SavestatePanel.DataContext = _savestateViewModel;

        _ymResampleLinear = IsEnvEnabled("EUTHERDRIVE_YM_RESAMPLE_LINEAR")
            || string.Equals(Environment.GetEnvironmentVariable("EUTHERDRIVE_YM_RESAMPLE"), "linear", StringComparison.OrdinalIgnoreCase);
        LoadSettings();
        if (!string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("EUTHERDRIVE_GAUNTDL_UI_WARMUP_STATE")))
        {
            if (IsEnvEnabled("EUTHERDRIVE_GAUNTDL_UI_FORCE_SPEED_LOCK"))
                _speedLockEnabled = true;
            if (double.TryParse(
                    Environment.GetEnvironmentVariable("EUTHERDRIVE_GAUNTDL_UI_SPEED_SCALE"),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double warmSpeedScale) &&
                double.IsFinite(warmSpeedScale))
            {
                _speedScale = Math.Clamp(warmSpeedScale, 0.05, 4.0);
            }
        }
        _ambientMusicController = new AmbientMusicController(GetAmbientMusicCachePath());
        _machineRoomMiniPlayerController = new MachineRoomMiniPlayerController(GetMachineRoomCoverCachePath());
        _ambientMusicController.StateChanged += OnAmbientMusicStateChanged;
        _machineRoomMiniPlayerController.StateChanged += OnMachineRoomMiniPlayerStateChanged;
        _machineRoomMiniPlayerController.VideoFrameReady += OnMachineRoomVideoFrameReady;
        _offworldMonitorViewModel = offworldMonitorViewModel ?? OffworldMonitorViewModel.CreatePreview();
        if (OffworldMonitorPanel != null)
            OffworldMonitorPanel.DataContext = _offworldMonitorViewModel;
        ConfigureUiEffects();
        ApplyWindowTransparencyForSkin(SkinManager.Instance.CurrentSkin);
        UpdateRootBackdropForSkin();
        UpdateBackdropDecorForSkin();
        UpdateEmbossTextureForSkin();
        UpdateReliefFramesForSkin();
        UpdateMetalSheenForSkin();
        UpdateLiquidChromeForSkin();
        RomPickerDialog.StartBackgroundBootCoverDeltaSync(_romLibraryPath);
        LoadTitleStats();
        ApplySnesSpecialRomOverrides();
        UpdateRecentRomCombo();
        UpdateTateButton();
        if (MasterVolumeSlider != null)
            MasterVolumeSlider.Value = _masterVolumePercent;
        if (MasterVolumeX2OverrideCheck != null)
            MasterVolumeX2OverrideCheck.IsChecked = _masterVolumeX2Override;
        UpdateMasterVolumeText();
        if (MachineRoomMusicVolumeSlider != null)
            MachineRoomMusicVolumeSlider.Value = _machineRoomMusicVolumePercent;
        UpdateMachineRoomMusicVolumeText();
        UpdateMachineRoomMp3FolderUi();
        if (PsgMixSlider != null)
            PsgMixSlider.Value = _psgMixPercent;
        UpdatePsgMixText();
        if (YmMixSlider != null)
            YmMixSlider.Value = _ymMixPercent;
        UpdateYmMixText();
        if (NoiseMixSlider != null)
            NoiseMixSlider.Value = _noiseMixPercent;
        UpdateNoiseMixText();
        if (AudioEnabledCheck != null)
            AudioEnabledCheck.IsChecked = _audioEnabled || AudioEnvEnabled;
        UpdateYmResampleUi();
        UpdateZ80CyclesMultUi();

        Focusable = true;
        AttachedToVisualTree += (_, __) => Focus();
        PropertyChanged += OnWindowPropertyChanged;
        Closing += OnMainWindowClosing;

        StatusText.Text = "Idle";

        _audioTimedEnabled = AudioTimedEnvEnabled;
        UpdatePadTypeFromUi();
        UpdateAutoFireRateText(_autoFireRateHz);
        if (SixButtonPadCheck != null)
        {
            SixButtonPadCheck.Checked += (_, _) => UpdatePadTypeFromUi();
            SixButtonPadCheck.Unchecked += (_, _) => UpdatePadTypeFromUi();
        }
        _mouseCaptureEnabled = MouseCaptureCheck?.IsChecked == true;
        if (MouseCaptureSensitivitySlider != null)
            MouseCaptureSensitivitySlider.Value = _mouseCaptureSensitivity;
        UpdateMouseCaptureSensitivityText();
        UpdateRegionOverrideCombo();
        UpdateFrameRateCombo();
        UpdateRomRegionHintText();
        UpdateSpeedLockUi();
        UpdateRenderSkipUi();
        UpdateSpeedUi();
        UpdateSmsOverscanUi();
        UpdateSegaCdOptionsUi();
        UpdateRenderBackendUi();
        UpdateSharpPixelsUi();
        UpdateAdvancedPixelFilterUi();
        UpdateCrtScanlinesUi();
        UpdateCrtPowerIntroUi();
        UpdateDangerousSportTitlesUi();
        _ambientMusicController.SetMasterVolumePercent(GetEffectiveMasterVolumePercent());
        _machineRoomMiniPlayerController.SetVolumePercent(_machineRoomMusicVolumePercent);
        _ambientMusicController.SetAudioEnabled(AudioEnabledCheck?.IsChecked == true || AudioEnvEnabled);
        UpdateMachineRoomUi(_ambientMusicController.GetSnapshot(), _machineRoomMiniPlayerController.GetSnapshot());
        _deckMonitorTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => MaybeUpdateDeckMonitorUi(force: true));
        _deckMonitorTimer.Start();
        _machineRoomSeekTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(180), DispatcherPriority.Normal, async (_, _) => await RefreshMachineRoomSeekAsync());
        _machineRoomSeekTimer.Start();
        _machineRoomSeekCommitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        _machineRoomSeekCommitTimer.Tick += async (_, _) =>
        {
            _machineRoomSeekCommitTimer.Stop();
            await _machineRoomMiniPlayerController.SeekAsync(_pendingMachineRoomSeekSeconds);
            UpdateMachineRoomSeekUi(_machineRoomMiniPlayerController.GetSnapshot());
        };
        MaybeUpdateDeckMonitorUi(force: true);
        _ = _offworldMonitorViewModel.InitializeAsync();

        // Initialize timer
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(16.666), DispatcherPriority.Render, (_, _) => Tick());
        _audioDebugEnabled = TraceUiAudio;
        if (AudioDebugCheck != null)
        {
            AudioDebugCheck.IsChecked = _audioDebugEnabled;
            AudioDebugCheck.Checked += OnAudioDebugToggle;
            AudioDebugCheck.Unchecked += OnAudioDebugToggle;
        }
        _pad2MirrorEnabled = Pad2MirrorDefault;
        if (Pad2MirrorCheck != null)
        {
            Pad2MirrorCheck.IsChecked = _pad2MirrorEnabled;
            Pad2MirrorCheck.Checked += OnPad2MirrorToggle;
            Pad2MirrorCheck.Unchecked += OnPad2MirrorToggle;
        }
        _inputTraceEnabled = TracePadUiDefault;
        if (InputTraceCheck != null)
        {
            InputTraceCheck.IsChecked = _inputTraceEnabled;
            InputTraceCheck.Checked += OnInputTraceToggle;
            InputTraceCheck.Unchecked += OnInputTraceToggle;
        }
        PsxAdapter.AnalogControllerEnabled = _psxAnalogControllerEnabled;
        PsxAdapter.FastLoadEnabled = _psxFastLoadEnabled;
        UpdateAudioDebugTimer();

        // Load ROM from command line if provided
        if (!string.IsNullOrEmpty(romPath) && (File.Exists(romPath) || Directory.Exists(romPath)))
        {
            StatusText.Text = $"Loading from CLI: {romPath}";
            _romPath = romPath;
            ApplyPsxSbiSelectionForRom(_romPath);
            AddRecentRom(_romPath);
            SaveSettings();
        }
        _presentOnUiAction = PresentPendingFrame;
        ApplyFullScreenLayout(WindowState == WindowState.FullScreen);
        ApplyUiScale();

        // Auto-start if ROM was loaded from CLI
        if (!string.IsNullOrEmpty(_romPath))
        {
            OnStart(null, null);
        }
    }

    private void ConfigureUiEffects()
    {
        _effectManager.EffectsEnabled = _uiEffectsEnabled;
        _effectManager.Register(
            "boot_disintegrate",
            new DisintegrateEffect
            {
                Intensity = _bootDisintegrateIntensity,
                FragmentSize = _bootDisintegrateFragmentSize
            });
        _effectManager.SetEffectEnabled("boot_disintegrate", _bootDisintegrateEnabled);
        _effectManager.BindEvent("rom_start", string.IsNullOrWhiteSpace(_romStartEffect) ? "boot_disintegrate" : _romStartEffect);
    }

    public ConsoleRegion RegionOverride
    {
        get => _regionOverride;
        private set => _regionOverride = value;
    }

    public ConsoleRegion RomRegionHint
    {
        get => _romRegionHint;
        private set => _romRegionHint = value;
    }

    private sealed record AutoFireButtonDefinition(string DisplayAction, string TargetAction);

    private sealed record AutoFireProfile(string Id, InputMappingSet MappingSet, AutoFireButtonDefinition[] Buttons);

    private static IEmulatorCore CreateCoreForRom(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            if (Ps2Adapter.IsSupportedPath(path))
                return new Ps2Adapter();

            OpticalDiscKind opticalDiscKind = OpticalDiscDetector.Detect(path);
            switch (opticalDiscKind)
            {
                case OpticalDiscKind.SegaCd:
                    return new EutherDrive.Core.SegaCd.SegaCdAdapter();
                case OpticalDiscKind.Psx:
                    return new PsxAdapter();
                case OpticalDiscKind.PceCd:
                    return new PceCdAdapter();
            }

            if (Path.GetExtension(path).Equals(".cue", StringComparison.OrdinalIgnoreCase))
                return new PceCdAdapter();
        }

        if (!string.IsNullOrWhiteSpace(path) && IsPceRom(path))
            return new PceCdAdapter();
        if (!string.IsNullOrWhiteSpace(path) && IsSega32XRom(path))
            return new MdTracerAdapter();
        if (!string.IsNullOrWhiteSpace(path) && IsMasterSystemRomPath(path))
            return new SmsGgAdapter();
        if (!string.IsNullOrWhiteSpace(path) && IsGbRom(path))
            return new GbAdapter();
        if (!string.IsNullOrWhiteSpace(path) && IsGbaRom(path))
            return new GbaAdapter();
        if (!string.IsNullOrWhiteSpace(path) && IsN64Rom(path))
            return new N64Adapter();
        if (!string.IsNullOrWhiteSpace(path) && EutherDrive.Core.Arcade.Cps1.Cps1DinoAdapter.IsSupportedArchive(path))
            return new EutherDrive.Core.Arcade.Cps1.Cps1DinoAdapter();
        if (!string.IsNullOrWhiteSpace(path) && EutherDrive.Core.Arcade.Cps2.Cps2DdsomAdapter.IsSupportedArchive(path))
            return new EutherDrive.Core.Arcade.Cps2.Cps2DdsomAdapter();
        if (!string.IsNullOrWhiteSpace(path) && EutherDrive.Core.Arcade.System32.System32Adapter.IsSupportedArchive(path))
            return new EutherDrive.Core.Arcade.System32.System32Adapter();
        if (!string.IsNullOrWhiteSpace(path) && EutherDrive.Core.Arcade.DataEast.Hshavoc.HshavocAdapter.IsSupportedArchive(path))
            return new EutherDrive.Core.Arcade.DataEast.Hshavoc.HshavocAdapter();
        if (!string.IsNullOrWhiteSpace(path) && Deco32Adapter.IsSupportedArchive(path))
            return new Deco32Adapter();
        if (!string.IsNullOrWhiteSpace(path) && BoogwingAdapter.IsSupportedArchive(path))
            return new BoogwingAdapter();
        if (!string.IsNullOrWhiteSpace(path) && EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter.IsSupportedPath(path))
        {
            ConfigureGauntletDarkLegacyUiBringup();
            return new EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter();
        }
        if (!string.IsNullOrWhiteSpace(path) && EutherDrive.Core.Arcade.Konami.TmntAdapter.IsSupportedArchive(path))
            return new EutherDrive.Core.Arcade.Konami.TmntAdapter();
        if (!string.IsNullOrWhiteSpace(path) && TaitoF2ThunderFoxAdapter.IsSupportedArchive(path))
            return new TaitoF2ThunderFoxAdapter();
        if (!string.IsNullOrWhiteSpace(path) && ArkanoidAdapter.IsSupportedArchive(path))
            return new ArkanoidAdapter();
        if (!string.IsNullOrWhiteSpace(path) && DariusGaidenAdapter.IsSupportedArchive(path))
            return new DariusGaidenAdapter();
        if (!string.IsNullOrWhiteSpace(path) && BatsugunAdapter.IsSupportedArchive(path))
            return new BatsugunAdapter();
        if (!string.IsNullOrWhiteSpace(path) && OutZoneAdapter.IsSupportedArchive(path))
            return new OutZoneAdapter();
        if (!string.IsNullOrWhiteSpace(path) && EutherDrive.Core.Arcade.Technos.XainSleenaAdapter.IsSupportedArchive(path))
            return new EutherDrive.Core.Arcade.Technos.XainSleenaAdapter();
        if (!string.IsNullOrWhiteSpace(path) && NeoGeoAdapter.IsSupportedArchive(path))
            return new NeoGeoAdapter();
        if (!string.IsNullOrWhiteSpace(path) && Pgm2Adapter.IsSupportedArchive(path))
            return new Pgm2Adapter();
        if (!string.IsNullOrWhiteSpace(path) && KovPgmAdapter.IsSupportedArchive(path))
            return new KovPgmAdapter();
        if (!string.IsNullOrWhiteSpace(path) && IsMegaDriveArchive(path))
            return new MdTracerAdapter();
        if (!string.IsNullOrWhiteSpace(path) && EutherDrive.Core.Arcade.McsArcadeAdapter.IsLikelyArcadeArchive(path))
            return new EutherDrive.Core.Arcade.McsArcadeAdapter();
        if (!string.IsNullOrWhiteSpace(path) && IsSnesRom(path))
            return new SnesAdapter();
        if (!string.IsNullOrWhiteSpace(path) && IsNesRom(path))
            return new NesAdapter();
        return new MdTracerAdapter();
    }

    private static void ConfigureGauntletDarkLegacyUiBringup()
    {
        // Apply the complete known-good Gauntlet profile for normal UI starts.
        // Individual environment overrides remain authoritative.
        EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter.ApplyBaselineBringupPreset();
    }

    private static bool IsPsxRom(string path)
    {
        return OpticalDiscDetector.Detect(path) == OpticalDiscKind.Psx;
    }

    private static bool IsSegaCdRom(string path)
    {
        return OpticalDiscDetector.Detect(path) == OpticalDiscKind.SegaCd;
    }

    private static bool IsPceRom(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".pce")
            return true;
        if (ext != ".cue")
            return false;

        OpticalDiscKind opticalDiscKind = OpticalDiscDetector.Detect(path);
        return opticalDiscKind is OpticalDiscKind.PceCd or OpticalDiscKind.Unknown;
    }

    private static bool IsN64Rom(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".z64" or ".n64" or ".v64";
    }

    private static bool IsGbaRom(string path)
    {
        string ext = GetEffectiveRomExtension(path);
        return ext is ".gba" or ".agb";
    }

    private static bool IsSega32XRom(string path)
    {
        string ext = GetEffectiveRomExtension(path);
        return ext is ".32x";
    }

    private static bool IsGbRom(string path)
    {
        string ext = GetEffectiveRomExtension(path);
        return ext is ".gb" or ".gbc";
    }

    private static bool IsMasterSystemRomPath(string path)
    {
        string ext = GetEffectiveRomExtension(path);
        return ext is ".sms" or ".sg" or ".gg";
    }

    private static string GetEffectiveRomExtension(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if ((ext is ".zip" or ".7z") && RomArchiveExtractor.TryGetArchiveRomEntryExtension(path, out string archiveExt))
            return archiveExt.ToLowerInvariant();

        return ext;
    }

    private static bool IsSnesRom(string path)
    {
        string fileExt = Path.GetExtension(path).ToLowerInvariant();
        string ext = GetEffectiveRomExtension(path);
        if (ext is ".smc" or ".sfc")
            return true;
        if (fileExt is ".zip" or ".7z")
            return false;
        if (ext is ".sms" or ".sg" or ".gg")
            return false;
        if (ext is ".nes")
            return false;
        if (ext is ".32x")
            return false;
        if (ext is ".md" or ".gen" or ".smd" or ".bin")
            return false;
        try
        {
            byte[] data = File.ReadAllBytes(path);
            if (LooksLikeMegaDriveHeader(data))
                return false;
            if (data.Length >= 0x8000 && LooksLikeSnesHeader(data, 0x7FC0))
                return true;
            if (data.Length >= 0x10000 && LooksLikeSnesHeader(data, 0xFFC0))
                return true;
        }
        catch
        {
            return false;
        }
        return false;
    }

    private static bool IsNesRom(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext != ".nes")
            return false;
        try
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length < 16)
                return false;
            return data[0] == (byte)'N'
                && data[1] == (byte)'E'
                && data[2] == (byte)'S'
                && data[3] == 0x1A;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsMegaDriveArchive(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not ".zip" and not ".7z")
            return false;

        return RomArchiveExtractor.TryExtractRom(path, out byte[] data, out _, out _, out _)
            && LooksLikeMegaDriveHeader(data);
    }

    private static bool LooksLikeMegaDriveHeader(byte[] data)
    {
        if (data.Length < 0x110)
            return false;
        ReadOnlySpan<byte> header = data.AsSpan(0x100, 0x20);
        ReadOnlySpan<byte> mdMagic1 = "SEGA MEGA DRIVE"u8;
        ReadOnlySpan<byte> mdMagic2 = "SEGA GENESIS"u8;
        return header.IndexOf(mdMagic1) >= 0 || header.IndexOf(mdMagic2) >= 0;
    }

    private static bool LooksLikeSnesHeader(byte[] data, int offset)
    {
        if (offset < 0 || offset + 21 > data.Length)
            return false;
        int printable = 0;
        for (int i = 0; i < 21; i++)
        {
            byte b = data[offset + i];
            if (b >= 0x20 && b <= 0x7E)
                printable++;
        }
        return printable >= 10;
    }

    private void OnFrameRateChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_frameRateUpdating)
            return;
        if (FrameRateCombo?.SelectedItem is not ComboBoxItem item)
            return;
        _frameRateMode = ParseFrameRateMode(item.Tag?.ToString());
        UpdateFrameRateCombo();
        ApplyFrameRateModeToCore(resetIfRunning: false);
        SaveSettings();
    }

    private void OnPsxFrameRateChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_frameRateUpdating)
            return;
        if (PsxFrameRateCombo?.SelectedItem is not ComboBoxItem item)
            return;
        _frameRateMode = ParseFrameRateMode(item.Tag?.ToString());
        UpdateFrameRateCombo();
        ApplyFrameRateModeToCore(resetIfRunning: false);
        SaveSettings();
    }

    private void UpdateEmuTargetFps()
    {
        double target = 60.0;
        if (_core is MdTracerAdapter adapter)
            target = adapter.GetTargetFps();
        else if (_core is SmsGgAdapter sms)
            target = sms.GetTargetFps();
        else if (_core is SnesAdapter snes)
            target = snes.GetTargetFps(RegionOverride);
        else if (_core is PceCdAdapter pce)
            target = pce.GetTargetFps();
        else if (_core is GbaAdapter gba)
            target = gba.GetTargetFps();
        else if (_core is PsxAdapter psx)
            target = psx.GetTargetFps();
        else if (_core is EutherDrive.Core.Sega32XAdapter s32x)
            target = s32x.GetTargetFps();
        else if (_core is Cps1DinoAdapter cps1)
            target = cps1.GetTargetFps();
        else if (_core is EutherDrive.Core.Arcade.Cps2.Cps2DdsomAdapter cps2)
            target = cps2.GetTargetFps();
        else if (_core is Deco32Adapter deco32)
            target = deco32.GetTargetFps();
        else if (_core is BoogwingAdapter boogwing)
            target = boogwing.GetTargetFps();
        else if (_core is EutherDrive.Core.Arcade.Konami.TmntAdapter tmnt)
            target = tmnt.GetTargetFps();
        else if (_core is Pgm2Adapter pgm2)
            target = pgm2.GetTargetFps();
        else if (_core is NeoGeoAdapter neoGeo)
            target = neoGeo.GetTargetFps();
        else if (_core is OutZoneAdapter outZone)
            target = outZone.GetTargetFps();
        else if (_core is BatsugunAdapter batsugun)
            target = batsugun.GetTargetFps();
        else if (_core is DariusGaidenAdapter dariusg)
            target = dariusg.GetTargetFps();
        else if (_core is ArkanoidAdapter arkanoid)
            target = arkanoid.GetTargetFps();
        Volatile.Write(ref _emuTargetFps, target);
    }

    private void UpdateSpeedLockUi()
    {
        if (SpeedLockCheck != null)
            SpeedLockCheck.IsChecked = _speedLockEnabled;
    }

    private void OnSpeedLockToggle(object? sender, RoutedEventArgs e)
    {
        _speedLockEnabled = SpeedLockCheck?.IsChecked == true;
        SaveSettings();
    }

    private void UpdateRenderSkipUi()
    {
        if (RenderSkipCheck != null)
            RenderSkipCheck.IsChecked = _renderSkipEnabled;
    }

    private void OnRenderSkipToggle(object? sender, RoutedEventArgs e)
    {
        _renderSkipEnabled = RenderSkipCheck?.IsChecked == true;
        _renderSkipCounter = 0;
        SaveSettings();
    }

    private void OnRenderBackendSliderChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingRenderBackendUi)
            return;

        RenderBackendMode mode = GetRenderBackendModeFromSlider(e.NewValue);
        SetRenderBackendMode(mode, save: true);
    }

    private void SetRenderBackendMode(RenderBackendMode mode, bool save)
    {
        if (_renderBackendMode == mode)
        {
            UpdateRenderBackendUi();
            return;
        }

        _renderBackendMode = mode;
        _renderBackendFallbackReason = null;
        UpdateRenderBackendUi();

        bool hadSurface = _renderSurface != null;
        bool hasCore = _core != null;
        if (hadSurface || hasCore)
        {
            ResetPresentationState(clearBitmap: true);
            if (_core != null)
            {
                EnsureBitmapFromCore();
                RenderFrame(_core);
            }
        }

        StatusText.Text = mode switch
        {
            RenderBackendMode.OpenGl => "Renderer: OpenGL",
            RenderBackendMode.Vulkan => RenderBackendConfig.StartupMode == RenderBackendMode.Vulkan
                ? "Renderer: Vulkan"
                : "Renderer: Vulkan (restart required)",
            _ => "Renderer: Bitmap"
        };
        MaybeUpdateDeckMonitorUi(force: true);

        if (save)
            SaveSettings();
    }

    private void UpdateSpeedUi()
    {
        if (SpeedSlider != null)
            SpeedSlider.Value = _speedScale;
        if (SpeedValueText != null)
            SpeedValueText.Text = $"{_speedScale * 100:0}%";
    }

    private void UpdateSmsOverscanUi()
    {
        if (SmsOverscanCheck != null)
            SmsOverscanCheck.IsChecked = _smsOverscanEnabled;
    }

    private void OnSmsOverscanToggle(object? sender, RoutedEventArgs e)
    {
        _smsOverscanEnabled = SmsOverscanCheck?.IsChecked == true;
        if (_core is MdTracerAdapter adapter)
            adapter.SetShowSmsOverscan(_smsOverscanEnabled);
        SaveSettings();
    }

    private void UpdateDangerousSportTitlesUi()
    {
        if (AllowDangerousSportTitlesCheck != null)
            AllowDangerousSportTitlesCheck.IsChecked = _allowDangerousSportTitles;
    }

    private void OnAllowDangerousSportTitlesToggle(object? sender, RoutedEventArgs e)
    {
        _allowDangerousSportTitles = AllowDangerousSportTitlesCheck?.IsChecked == true;
        StatusText.Text = _allowDangerousSportTitles
            ? "Dangerous sport titles are allowed, but warnings remain active."
            : "SportShield is blocking dangerous sport titles.";
        SaveSettings();
    }

    private void OnMainWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        _timer.Stop();
        StopEmuLoop();
        StopAudioEngine();
        EndTrackedPlaySession();
        DisposeCurrentCore();
        _deckMonitorTimer.Stop();
        _machineRoomSeekTimer.Stop();
        _machineRoomSeekCommitTimer.Stop();
        _ambientMusicController.StateChanged -= OnAmbientMusicStateChanged;
        _machineRoomMiniPlayerController.StateChanged -= OnMachineRoomMiniPlayerStateChanged;
        _machineRoomMiniPlayerController.VideoFrameReady -= OnMachineRoomVideoFrameReady;
        _ambientMusicController.Dispose();
        _machineRoomMiniPlayerController.Dispose();
        _offworldMonitorViewModel.Dispose();
        DisposeAmbientMusicCoverBitmap();
        _machineRoomMiniMediaSurface?.Dispose();
        _machineRoomMiniMediaSurface = null;
        _machineRoomBigMediaSurface?.Dispose();
        _machineRoomBigMediaSurface = null;
        _machineRoomMiniEmulatorSurface?.Dispose();
        _machineRoomMiniEmulatorSurface = null;
    }

    private void OnSpeedSliderChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        _speedScale = e.NewValue;
        if (SpeedValueText != null)
            SpeedValueText.Text = $"{_speedScale * 100:0}%";
        SaveSettings();
    }

    private void OnApplyCpuCycles(object? sender, RoutedEventArgs e)
    {
        if (_core is not MdTracerAdapter adapter)
        {
            StatusText.Text = "CPU cycles: no tracing core";
            return;
        }

        if (int.TryParse(CpuCyclesTextBox.Text, out var cycles) && cycles > 0)
        {
            adapter.SetCpuCyclesPerLine(cycles);
            StatusText.Text = $"Cycles/line locked at {cycles}";
        }
        else
        {
            StatusText.Text = "Invalid cycles value";
        }
    }

    private void OnRegionOverrideChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_regionOverrideUpdating)
            return;

        if (RegionOverrideCombo?.SelectedItem is not ComboBoxItem item)
            return;

        string tag = item.Tag?.ToString() ?? "Auto";
        ConsoleRegion region = tag switch
        {
            "JP" => ConsoleRegion.JP,
            "US" => ConsoleRegion.US,
            "EU" => ConsoleRegion.EU,
            _ => ConsoleRegion.Auto
        };

        SetRegionOverride(region, resetIfRunning: true, persist: true);
    }

    private void OnUseRomRegion(object? sender, RoutedEventArgs e)
    {
        if (RomRegionHint == ConsoleRegion.Auto)
        {
            StatusText.Text = "ROM region hint unavailable.";
            return;
        }

        SetRegionOverride(RomRegionHint, resetIfRunning: true, persist: true);
        StatusText.Text = $"Region override set to ROM hint ({RomRegionHint}).";
    }

    private void HookInput()
    {
        Focusable = true;

        AddHandler(KeyDownEvent, HandleKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyUpEvent, HandleKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);

        // klick var som helst (utom textfält) => ta tillbaka fokus
        PointerPressed += (_, args) =>
        {
            if (args.Source is TextBox)
                return;
            Focus();
            if (WindowState == WindowState.FullScreen && _cursorHidden && !IsMouseCaptureActive())
            {
                ShowCursor();
                ResetCursorHideTimer();
            }
        };

        InitGamepadInput();
    }

    private void InitGamepadInput()
    {
        try
        {
            _sdl = SdlApi.GetApi();
            int rc = _sdl.Init(SdlApi.InitGamecontroller | SdlApi.InitJoystick | SdlApi.InitEvents);
            if (rc != 0)
            {
                Console.WriteLine("[Gamepad] SDL init failed: " + _sdl.GetErrorS());
                _sdlInputInitialized = false;
                return;
            }

            _sdlInputInitialized = true;
            TryOpenGamepads();
            Console.WriteLine("[Gamepad] SDL gamepad input initialized");
        }
        catch (Exception ex)
        {
            Console.WriteLine("[Gamepad] SDL init exception: " + ex.Message);
            _sdlInputInitialized = false;
        }
    }

    private void HookMouseMovement()
    {
        PointerMoved += (_, args) =>
        {
            var position = args.GetPosition(this);
            HandleMouseMovement(position);
        };
    }

    private void HookPsxMouseCapture()
    {
        if (InputSurface == null)
            return;

        InputSurface.PointerMoved += OnInputSurfacePointerMoved;
        InputSurface.PointerPressed += OnInputSurfacePointerPressed;
        InputSurface.PointerReleased += OnInputSurfacePointerReleased;
        InputSurface.PointerCaptureLost += OnInputSurfacePointerCaptureLost;
        InputSurface.SizeChanged += (_, _) => UpdatePresentationLayout();
    }

    private void HandleKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && IsMouseCaptureActive())
        {
            DeactivateMouseCapture();
            e.Handled = true;
            return;
        }

        if (_core != null &&
            IsArcadeInputCore(_core) &&
            _inputMappings.Arcade.KeyboardMappings.TryGetValue("Coin", out Key coinKey) &&
            (e.Key == coinKey || (coinKey == Key.D5 && e.Key == Key.NumPad5)))
        {
            bool firstPress;
            lock (_keysDown)
                firstPress = _keysDown.Add(e.Key);
            if (firstPress)
            {
                // A short desktop key tap can otherwise begin and end between
                // two emulation input samples. Queue the same bounded arcade
                // pulse as the on-screen Insert Coin action.
                Interlocked.Exchange(ref _coinPulseFrames, 2);
                StatusText.Text = "Coin inserted";
                Console.WriteLine($"[INPUT] Arcade coin hotkey key={e.Key}");
            }
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F9 && e.KeyModifiers == KeyModifiers.None)
        {
            TriggerDebugSnapshotHotkey();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F9 && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (_core is MdTracerAdapter adapter)
                adapter.TriggerSmsDump();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.T && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            _ = RunToneTestAsync();
        }
        else if (e.Key == Key.F1)
        {
            ToggleFullScreen();
        }
        else if (HandleSavestateHotkey(e.Key))
        {
            e.Handled = true;
            return;
        }

        lock (_keysDown)
            _keysDown.Add(e.Key);
        if (e.PhysicalKey != PhysicalKey.None)
        {
            lock (_physicalKeysDown)
                _physicalKeysDown.Add(e.PhysicalKey);
        }
        e.Handled = true;
    }

    private void TriggerDebugSnapshotHotkey()
    {
        string dumpDir = Path.Combine(Environment.CurrentDirectory, "logs", "snapshots");
        string? snapshotBase = null;

        if (_core is MdTracerAdapter md)
            snapshotBase = md.CaptureDebugSnapshot(dumpDir);
        else if (_core is HshavocAdapter hshavoc)
            snapshotBase = hshavoc.CaptureDebugSnapshot(dumpDir);
        else if (_core is PceCdAdapter pce)
            snapshotBase = pce.CaptureDebugSnapshot(dumpDir);

        if (!string.IsNullOrWhiteSpace(snapshotBase))
            Console.WriteLine($"[SNAPSHOT] {snapshotBase}");
    }

    private void HandleKeyUp(object? sender, KeyEventArgs e)
    {
        lock (_keysDown)
            _keysDown.Remove(e.Key);
        if (e.PhysicalKey != PhysicalKey.None)
        {
            lock (_physicalKeysDown)
                _physicalKeysDown.Remove(e.PhysicalKey);
        }
        e.Handled = true;
    }

    private bool IsKeyDownMapped(Key key)
    {
        lock (_keysDown)
            return _keysDown.Contains(key);
    }

    private bool IsPhysicalKeyDown(PhysicalKey key)
    {
        lock (_physicalKeysDown)
            return _physicalKeysDown.Contains(key);
    }

    private bool HandleSavestateHotkey(Key key)
    {
        return key switch
        {
            Key.F5 => TryInvokeCommand(_savestateViewModel.SaveSlot1Command),
            Key.F6 => TryInvokeCommand(_savestateViewModel.SaveSlot2Command),
            Key.F7 => TryInvokeCommand(_savestateViewModel.SaveSlot3Command),
            Key.F8 => TryInvokeCommand(_savestateViewModel.LoadSlot1Command),
            Key.F9 => TryInvokeCommand(_savestateViewModel.LoadSlot2Command),
            Key.F10 => TryInvokeCommand(_savestateViewModel.LoadSlot3Command),
            _ => false
        };
    }

    private static bool TryInvokeCommand(ICommand command)
    {
        if (command == null)
            return false;
        if (!command.CanExecute(null))
            return false;
        command.Execute(null);
        return true;
    }

    private void OnAutoFireToggle(object? sender, RoutedEventArgs e)
    {
        if (_updatingAutoFireUi)
            return;
        UpdateAutoFireMask();
    }

    private void OnSharpPixelsToggle(object? sender, RoutedEventArgs e)
    {
        _sharpPixelsEnabled = SharpPixelsCheck?.IsChecked != false;
        UpdateSharpPixelsUi();
        UpdateAdvancedPixelFilterUi();
        SaveSettings();
    }

    private void OnAdvancedPixelFilterToggle(object? sender, RoutedEventArgs e)
    {
        _advancedPixelFilterEnabled = AdvancedPixelFilterCheck?.IsChecked == true;
        UpdateAdvancedPixelFilterUi();
        SaveSettings();
    }

    private void OnCrtScanlinesToggle(object? sender, RoutedEventArgs e)
    {
        _crtScanlinesEnabled = CrtScanlinesCheck?.IsChecked == true;
        UpdateCrtScanlinesUi();
        SaveSettings();
    }

    private void OnCrtPowerIntroToggle(object? sender, RoutedEventArgs e)
    {
        _crtPowerIntroEnabled = CrtPowerIntroCheck?.IsChecked != false;
        UpdateCrtPowerIntroUi();
        if (!_crtPowerIntroEnabled)
            StopCrtPowerIntro(revealContent: _core != null, showSplash: _core == null);
        SaveSettings();
    }

    private void OnCrtScanlineStrengthChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingCrtScanlineUi)
            return;
        int strength = ClampPercent((int)Math.Round(e.NewValue));
        _crtScanlineStrengthPercent = strength;
        UpdateCrtScanlinesUi();
        SaveSettings();
    }

    private void UpdateSharpPixelsUi()
    {
        if (SharpPixelsCheck != null)
            SharpPixelsCheck.IsChecked = _sharpPixelsEnabled;
        if (_renderSurface?.View is not Image renderImage)
            return;
        RenderOptions.SetBitmapInterpolationMode(
            renderImage,
            _sharpPixelsEnabled ? BitmapInterpolationMode.None : BitmapInterpolationMode.MediumQuality);
    }

    private void UpdateRenderBackendUi()
    {
        _updatingRenderBackendUi = true;
        try
        {
            if (RenderBackendSlider != null)
                RenderBackendSlider.Value = GetRenderBackendSliderValue(_renderBackendMode);

            UpdateRenderBackendLabel(RenderBackendBitmapLabel, _renderBackendMode == RenderBackendMode.Bitmap, "#E9F3FF");
            UpdateRenderBackendLabel(RenderBackendOpenGlLabel, _renderBackendMode == RenderBackendMode.OpenGl, "#7BF0D5");
            UpdateRenderBackendLabel(RenderBackendVulkanLabel, _renderBackendMode == RenderBackendMode.Vulkan, "#FFC56B");

            if (RenderBackendStateText != null)
            {
                bool activeAccelerated = _renderSurface is IAcceleratedRenderSurface;
                bool activeVulkan = _renderSurface is VulkanRenderSurface;
                RenderBackendStateText.Text = GetRenderBackendStateText(activeAccelerated, activeVulkan);
                RenderBackendStateText.Foreground = new SolidColorBrush(Color.Parse(GetRenderBackendStateColor(activeAccelerated, activeVulkan)));
            }
        }
        finally
        {
            _updatingRenderBackendUi = false;
        }
    }

    private static RenderBackendMode GetRenderBackendModeFromSlider(double value)
    {
        int step = (int)Math.Round(Math.Clamp(value, 0.0, 2.0));
        return step switch
        {
            1 => RenderBackendMode.OpenGl,
            2 => RenderBackendMode.Vulkan,
            _ => RenderBackendMode.Bitmap
        };
    }

    private static int GetRenderBackendSliderValue(RenderBackendMode mode)
        => mode switch
        {
            RenderBackendMode.OpenGl => 1,
            RenderBackendMode.Vulkan => 2,
            _ => 0
        };

    private static void UpdateRenderBackendLabel(TextBlock? label, bool isActive, string activeColor)
    {
        if (label == null)
            return;

        label.Opacity = isActive ? 1.0 : 0.45;
        label.Foreground = isActive
            ? new SolidColorBrush(Color.Parse(activeColor))
            : new SolidColorBrush(Color.Parse("#7F90A7"));
    }

    private string GetRenderBackendStateText(bool activeAccelerated, bool activeVulkan)
    {
        bool linuxVulkanPresenterOnGlShell = OperatingSystem.IsLinux()
            && _renderBackendMode == RenderBackendMode.Vulkan
            && activeVulkan
            && !RenderBackendConfig.UsesVulkanShellRenderer;

        return _renderBackendMode switch
        {
            RenderBackendMode.OpenGl => activeAccelerated
                ? "Active: OpenGL"
                : string.IsNullOrWhiteSpace(_renderBackendFallbackReason)
                    ? "Active: Bitmap fallback"
                    : $"Active: Bitmap fallback ({_renderBackendFallbackReason})",
            RenderBackendMode.Vulkan => !RenderBackendConfig.SupportsVulkanPlatform
                ? "Active: Bitmap (Vulkan unsupported)"
                : linuxVulkanPresenterOnGlShell
                    ? "Active: Vulkan presenter / UI GL"
                : activeVulkan && RenderBackendConfig.StartupMode == RenderBackendMode.Vulkan
                    ? "Active: Vulkan"
                    : activeVulkan
                        ? "Active: Vulkan presenter (desktop backend on restart)"
                        : string.IsNullOrWhiteSpace(_renderBackendFallbackReason)
                            ? "Active: Bitmap fallback"
                            : $"Active: Bitmap fallback ({_renderBackendFallbackReason})",
            _ => "Active: Bitmap"
        };
    }

    private string GetRenderBackendStateColor(bool activeAccelerated, bool activeVulkan)
    {
        return _renderBackendMode switch
        {
            RenderBackendMode.OpenGl when !activeAccelerated => "#FF9A8A",
            RenderBackendMode.OpenGl => "#7BF0D5",
            RenderBackendMode.Vulkan when !RenderBackendConfig.SupportsVulkanPlatform => "#FF9A8A",
            RenderBackendMode.Vulkan when activeVulkan => "#FFC56B",
            RenderBackendMode.Vulkan => "#FF9A8A",
            _ => "#9FB3C8"
        };
    }

    private void UpdateAdvancedPixelFilterUi()
    {
        if (AdvancedPixelFilterCheck != null)
        {
            AdvancedPixelFilterCheck.IsChecked = _advancedPixelFilterEnabled;
            AdvancedPixelFilterCheck.IsEnabled = _sharpPixelsEnabled;
        }
    }

    private void UpdateCrtScanlinesUi()
    {
        _updatingCrtScanlineUi = true;
        try
        {
            if (CrtScanlinesCheck != null)
                CrtScanlinesCheck.IsChecked = _crtScanlinesEnabled;
            if (CrtScanlineStrengthSlider != null)
            {
                CrtScanlineStrengthSlider.Value = _crtScanlineStrengthPercent;
                CrtScanlineStrengthSlider.IsEnabled = _crtScanlinesEnabled;
            }
            if (CrtScanlineStrengthText != null)
                CrtScanlineStrengthText.Text = $"{_crtScanlineStrengthPercent}%";
        }
        finally
        {
            _updatingCrtScanlineUi = false;
        }
    }

    private void UpdateCrtPowerIntroUi()
    {
        if (CrtPowerIntroCheck != null)
            CrtPowerIntroCheck.IsChecked = _crtPowerIntroEnabled;
    }

    private bool ShouldRunCrtPowerIntroOnStart()
        => _crtPowerIntroEnabled
            && (UseDummyCoreCheck?.IsChecked == true || !string.IsNullOrWhiteSpace(_romPath));

    private void PrepareCrtPowerIntroForStart()
    {
        StopCrtPowerIntro(revealContent: false, showSplash: false);
        if (!ShouldRunCrtPowerIntroOnStart())
        {
            if (SplashImage != null)
                SplashImage.IsVisible = true;
            if (ScreenContentRoot != null)
                ScreenContentRoot.IsVisible = true;
            return;
        }

        _crtPowerIntroPending = true;
        ApplyCrtPowerIntroScale(CrtPowerIntroMinScale, CrtPowerIntroMinScale);
        if (ScreenContentRoot != null)
            ScreenContentRoot.IsVisible = false;
        if (SplashImage != null)
            SplashImage.IsVisible = false;
        if (CrtPowerIntroFlash != null)
        {
            CrtPowerIntroFlash.IsVisible = true;
            CrtPowerIntroFlash.Opacity = 0;
        }
    }

    private void MaybeStartCrtPowerIntro()
    {
        if (!_crtPowerIntroPending || _crtPowerIntroRunning)
            return;

        _crtPowerIntroPending = false;
        _crtPowerIntroRunning = true;
        _crtPowerIntroStartTicks = Stopwatch.GetTimestamp();

        if (_crtPowerIntroTimer == null)
        {
            _crtPowerIntroTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(16.0),
                DispatcherPriority.Normal,
                (_, _) => TickCrtPowerIntro());
        }

        TickCrtPowerIntro();
        _crtPowerIntroTimer.Start();
    }

    private void TickCrtPowerIntro()
    {
        if (!_crtPowerIntroRunning)
        {
            _crtPowerIntroTimer?.Stop();
            return;
        }

        double elapsedMs = (Stopwatch.GetTimestamp() - _crtPowerIntroStartTicks) * 1000.0 / Stopwatch.Frequency;
        if (elapsedMs >= CrtPowerIntroTotalDurationMs)
        {
            StopCrtPowerIntro(revealContent: true, showSplash: false);
            return;
        }

        double scaleX;
        double scaleY;
        double flashOpacity;
        if (elapsedMs <= CrtPowerIntroBlackoutDurationMs)
        {
            if (ScreenContentRoot != null)
                ScreenContentRoot.IsVisible = false;
            ApplyCrtPowerIntroScale(CrtPowerIntroMinScale, CrtPowerIntroMinScale);
            if (CrtPowerIntroFlash != null)
            {
                CrtPowerIntroFlash.IsVisible = false;
                CrtPowerIntroFlash.Opacity = 0;
            }
            return;
        }

        if (ScreenContentRoot != null)
            ScreenContentRoot.IsVisible = true;
        if (CrtPowerIntroFlash != null)
            CrtPowerIntroFlash.IsVisible = true;

        double introElapsedMs = elapsedMs - CrtPowerIntroBlackoutDurationMs;
        if (introElapsedMs <= CrtPowerIntroHorizontalDurationMs)
        {
            double phase = EaseOutCubic(introElapsedMs / CrtPowerIntroHorizontalDurationMs);
            scaleX = Lerp(CrtPowerIntroMinScale, 1.0, phase);
            scaleY = CrtPowerIntroMinScale;
            flashOpacity = Lerp(1.0, 0.94, phase);
        }
        else
        {
            double phase = EaseOutCubic((introElapsedMs - CrtPowerIntroHorizontalDurationMs) / CrtPowerIntroVerticalDurationMs);
            scaleX = 1.0;
            scaleY = Lerp(CrtPowerIntroMinScale, 1.0, phase);
            flashOpacity = Lerp(0.94, 0.0, phase);
        }

        ApplyCrtPowerIntroScale(scaleX, scaleY);
        if (CrtPowerIntroFlash != null)
            CrtPowerIntroFlash.Opacity = flashOpacity;
    }

    private void StopCrtPowerIntro(bool revealContent, bool showSplash)
    {
        _crtPowerIntroPending = false;
        _crtPowerIntroRunning = false;
        _crtPowerIntroTimer?.Stop();
        ResetCrtPowerIntroVisualState(showSplash, revealContent);
    }

    private void ResetCrtPowerIntroVisualState(bool showSplash, bool revealContent)
    {
        ApplyCrtPowerIntroScale(1.0, 1.0);
        if (ScreenContentRoot != null)
            ScreenContentRoot.IsVisible = revealContent;
        if (SplashImage != null)
            SplashImage.IsVisible = showSplash;
        if (CrtPowerIntroFlash != null)
        {
            CrtPowerIntroFlash.IsVisible = false;
            CrtPowerIntroFlash.Opacity = 0;
        }
    }

    private void ApplyCrtPowerIntroScale(double scaleX, double scaleY)
    {
        _screenContentScaleTransform.ScaleX = scaleX;
        _screenContentScaleTransform.ScaleY = scaleY;
        _crtPowerIntroFlashScaleTransform.ScaleX = scaleX;
        _crtPowerIntroFlashScaleTransform.ScaleY = scaleY;

        if (ScreenContentRoot != null)
        {
            ScreenContentRoot.InvalidateVisual();
        }
        if (CrtPowerIntroFlash != null)
        {
            CrtPowerIntroFlash.InvalidateVisual();
        }
    }

    private static double EaseOutCubic(double value)
    {
        double t = Math.Clamp(value, 0.0, 1.0);
        double inv = 1.0 - t;
        return 1.0 - (inv * inv * inv);
    }

    private static double Lerp(double start, double end, double t)
        => start + ((end - start) * Math.Clamp(t, 0.0, 1.0));

    private void RefreshAutoFireUi()
    {
        if (AutoFireButtonsPanel == null)
            return;

        StoreCurrentAutoFireSelections();

        AutoFireProfile profile = GetCurrentAutoFireProfile();
        HashSet<string> selectedTargets = GetAutoFireSelectionSet(profile.Id);
        _activeAutoFireProfileId = profile.Id;

        _updatingAutoFireUi = true;
        try
        {
            AutoFireButtonsPanel.Children.Clear();
            _autoFireButtons.Clear();

            int buttonsPerRow = Math.Min(AutoFireButtonsPerRow, Math.Max(1, profile.Buttons.Length));
            StackPanel? row = null;

            for (int i = 0; i < profile.Buttons.Length; i++)
            {
                if (i % buttonsPerRow == 0)
                {
                    row = new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        Spacing = 4
                    };
                    AutoFireButtonsPanel.Children.Add(row);
                }

                AutoFireButtonDefinition definition = profile.Buttons[i];
                var button = new ToggleButton
                {
                    Content = GetAutoFireButtonLabel(profile.MappingSet, definition),
                    IsChecked = selectedTargets.Contains(definition.TargetAction),
                    Tag = definition.TargetAction,
                    HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center
                };
                button.Classes.Add("autofire");
                button.Checked += OnAutoFireToggle;
                button.Unchecked += OnAutoFireToggle;
                row?.Children.Add(button);
                _autoFireButtons.Add(button);
            }
        }
        finally
        {
            _updatingAutoFireUi = false;
        }

        UpdateAutoFireMask();
    }

    private AutoFireProfile GetCurrentAutoFireProfile()
    {
        if (_core != null)
            return GetAutoFireProfileForCore(_core);
        if (!string.IsNullOrWhiteSpace(_romPath))
            return GetAutoFireProfileForPath(_romPath);
        bool useSixButtonPad = (PadType)Volatile.Read(ref _padTypeRaw) == PadType.SixButton;
        return CreateMdFamilyAutoFireProfile("md", useSixButtonPad);
    }

    private AutoFireProfile GetAutoFireProfileForCore(IEmulatorCore core)
    {
        bool useSixButtonPad = (PadType)Volatile.Read(ref _padTypeRaw) == PadType.SixButton;
        return core switch
        {
            PsxAdapter => new AutoFireProfile("psx", _inputMappings.Psx, s_autoFireMdSixButtonButtons),
            NeoGeoAdapter => new AutoFireProfile("arcade", _inputMappings.Arcade, s_autoFireArcadeButtons),
            OutZoneAdapter => new AutoFireProfile("arcade", _inputMappings.Arcade, s_autoFireArcadeButtons),
            Pgm2Adapter => new AutoFireProfile("arcade", _inputMappings.Arcade, s_autoFireArcadeButtons),
            KovPgmAdapter => new AutoFireProfile("arcade", _inputMappings.Arcade, s_autoFireArcadeButtons),
            TaitoF2ThunderFoxAdapter => new AutoFireProfile("arcade", _inputMappings.Arcade, s_autoFireArcadeButtons),
            ArkanoidAdapter => new AutoFireProfile("arcade", _inputMappings.Arcade, s_autoFireArcadeButtons),
            BatsugunAdapter => new AutoFireProfile("arcade", _inputMappings.Arcade, s_autoFireArcadeButtons),
            McsArcadeAdapter => new AutoFireProfile("arcade", _inputMappings.Arcade, s_autoFireArcadeButtons),
            PceCdAdapter => CreatePceAutoFireProfile(useSixButtonPad),
            GbaAdapter => new AutoFireProfile("gba", _inputMappings.Snes, s_autoFireSnesButtons),
            SnesAdapter => new AutoFireProfile("snes", _inputMappings.Snes, s_autoFireSnesButtons),
            NesAdapter => new AutoFireProfile("nes", _inputMappings.Snes, s_autoFireTwoButtonButtons),
            SmsGgAdapter => new AutoFireProfile("sms", _inputMappings.MdSms, s_autoFireTwoButtonButtons),
            MdTracerAdapter md when md.IsMasterSystemMode => new AutoFireProfile("sms", _inputMappings.MdSms, s_autoFireTwoButtonButtons),
            MdTracerAdapter => CreateMdFamilyAutoFireProfile("md", useSixButtonPad),
            EutherDrive.Core.SegaCd.SegaCdAdapter => CreateMdFamilyAutoFireProfile("sega-cd", useSixButtonPad),
            N64Adapter => CreateMdFamilyAutoFireProfile("n64", useSixButtonPad),
            _ => GetAutoFireProfileForPath(_romPath)
        };
    }

    private AutoFireProfile GetAutoFireProfileForPath(string? path)
    {
        bool useSixButtonPad = (PadType)Volatile.Read(ref _padTypeRaw) == PadType.SixButton;
        if (string.IsNullOrWhiteSpace(path))
            return CreateMdFamilyAutoFireProfile("md", useSixButtonPad);
        if (IsPsxRom(path))
            return new AutoFireProfile("psx", _inputMappings.Psx, s_autoFireMdSixButtonButtons);
        if (NeoGeoAdapter.IsSupportedArchive(path))
            return new AutoFireProfile("arcade", _inputMappings.Arcade, s_autoFireArcadeButtons);
        if (IsPceRom(path))
            return CreatePceAutoFireProfile(useSixButtonPad);
        if (IsGbRom(path))
            return new AutoFireProfile("gb", _inputMappings.Snes, s_autoFireTwoButtonButtons);
        if (IsGbaRom(path))
            return new AutoFireProfile("gba", _inputMappings.Snes, s_autoFireSnesButtons);
        if (IsNesRom(path))
            return new AutoFireProfile("nes", _inputMappings.Snes, s_autoFireTwoButtonButtons);
        if (IsSnesRom(path))
            return new AutoFireProfile("snes", _inputMappings.Snes, s_autoFireSnesButtons);
        if (IsMasterSystemRomPath(path))
            return new AutoFireProfile("sms", _inputMappings.MdSms, s_autoFireTwoButtonButtons);
        return CreateMdFamilyAutoFireProfile("md", useSixButtonPad);
    }

    private AutoFireProfile CreateMdFamilyAutoFireProfile(string idBase, bool useSixButtonPad)
        => new(
            useSixButtonPad ? $"{idBase}-6" : $"{idBase}-3",
            _inputMappings.MdSms,
            useSixButtonPad ? s_autoFireMdSixButtonButtons : s_autoFireMdThreeButtonButtons);

    private AutoFireProfile CreatePceAutoFireProfile(bool useSixButtonPad)
        => new(
            useSixButtonPad ? "pce-6" : "pce-2",
            _inputMappings.Pce,
            useSixButtonPad ? s_autoFireMdSixButtonButtons : s_autoFireTwoButtonButtons);

    private HashSet<string> GetAutoFireSelectionSet(string profileId)
    {
        if (!_autoFireSelectionsByProfile.TryGetValue(profileId, out HashSet<string>? selected))
        {
            selected = new HashSet<string>(StringComparer.Ordinal);
            _autoFireSelectionsByProfile[profileId] = selected;
        }

        return selected;
    }

    private void StoreCurrentAutoFireSelections()
    {
        if (_autoFireButtons.Count == 0)
            return;

        HashSet<string> selectedTargets = GetAutoFireSelectionSet(_activeAutoFireProfileId);
        selectedTargets.Clear();

        foreach (ToggleButton button in _autoFireButtons)
        {
            if (button.IsChecked == true && button.Tag is string targetAction)
                selectedTargets.Add(targetAction);
        }
    }

    private static string GetAutoFireButtonLabel(InputMappingSet mappingSet, AutoFireButtonDefinition definition)
    {
        if (mappingSet.KeyboardMappings.TryGetValue(definition.DisplayAction, out Key key))
            return FormatAutoFireKeyLabel(key);
        return definition.DisplayAction;
    }

    private static string FormatAutoFireKeyLabel(Key key)
    {
        string label = key switch
        {
            Key.LeftShift or Key.RightShift => "Shift",
            Key.Enter => "Enter",
            Key.Space => "Space",
            Key.OemPlus => "+",
            Key.OemMinus => "-",
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            _ => key.ToString()
        };

        if (label.Length == 2 && label[0] == 'D' && char.IsDigit(label[1]))
            return label[1].ToString();

        return label;
    }

    private static int GetAutoFireBit(string action)
        => action switch
        {
            "A" => AutoFireBitA,
            "B" => AutoFireBitB,
            "C" => AutoFireBitC,
            "X" => AutoFireBitX,
            "Y" => AutoFireBitY,
            "Z" => AutoFireBitZ,
            _ => 0
        };

    private void UpdateAutoFireMask()
    {
        int mask = 0;
        StoreCurrentAutoFireSelections();
        foreach (ToggleButton button in _autoFireButtons)
        {
            if (button.IsChecked == true && button.Tag is string action)
                mask |= GetAutoFireBit(action);
        }
        Volatile.Write(ref _autoFireMask, mask);
    }

    private void OnAutoFireRateChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        int rate = (int)Math.Round(e.NewValue);
        rate = Math.Clamp(rate, AutoFireRateMin, AutoFireRateMax);
        Volatile.Write(ref _autoFireRateHz, rate);
        UpdateAutoFireRateText(rate);
    }

    private void UpdateAutoFireRateText(int rate)
    {
        if (AutoFireRateText != null)
            AutoFireRateText.Text = $"{rate}Hz";
    }

    private void HandleMouseMovement(Point position)
    {
        if (!IsMouseCaptureActive() && WindowState == WindowState.FullScreen && _cursorHidden)
        {
            ShowCursor();
            ResetCursorHideTimer();
        }
        _lastMousePosition = position;
    }

    private void OnInputSurfacePointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender is not InputElement element || !TryActivateMouseCapture(e, element))
            return;

        Point position = e.GetPosition(this);
        lock (_mouseCaptureStateLock)
        {
            _mousePadAccumX += (position.X - _mouseCaptureLastPosition.X) * _mouseCaptureSensitivity;
            _mousePadAccumY += (position.Y - _mouseCaptureLastPosition.Y) * _mouseCaptureSensitivity;
            _mouseCaptureLastPosition = position;
        }

        e.Handled = true;
    }

    private void OnInputSurfacePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not InputElement element || !TryActivateMouseCapture(e, element))
            return;

        UpdateMousePadButtons(e);
        e.Handled = true;
    }

    private void OnInputSurfacePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!IsMouseCaptureActive())
            return;

        UpdateMousePadButtons(e);
        e.Handled = true;
    }

    private void OnInputSurfacePointerCaptureLost(object? sender, RoutedEventArgs e)
    {
        if (IsMouseCaptureActive())
            DeactivateMouseCapture(updateStatus: false);
    }

    private bool TryActivateMouseCapture(PointerEventArgs e, InputElement element)
    {
        if (!_mouseCaptureEnabled || _core is not PsxAdapter)
            return false;
        if (e.Pointer.Type != PointerType.Mouse)
            return false;

        bool activated = false;
        Point position = e.GetPosition(this);
        lock (_mouseCaptureStateLock)
        {
            if (!_mouseCaptureActive)
            {
                _mouseCaptureActive = true;
                _mouseCapturePointer = e.Pointer;
                _mouseCaptureLastPosition = position;
                _mousePadAccumX = 0;
                _mousePadAccumY = 0;
                _mousePadPrimaryDown = false;
                _mousePadSecondaryDown = false;
                activated = true;
            }
        }

        if (activated)
        {
            e.Pointer.Capture(element);
            Focus();
            element.Focus();
            StopCursorHideTimer();
            HideCursor();
            StatusText.Text = "PSX mouse capture active. Press Esc to release.";
        }

        return true;
    }

    private void UpdateMousePadButtons(PointerEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(this);
        lock (_mouseCaptureStateLock)
        {
            _mousePadPrimaryDown = point.Properties.IsLeftButtonPressed;
            _mousePadSecondaryDown = point.Properties.IsRightButtonPressed;
        }
    }

    private bool IsMouseCaptureActive()
    {
        lock (_mouseCaptureStateLock)
            return _mouseCaptureActive;
    }

    private void DeactivateMouseCapture(bool updateStatus = true)
    {
        bool wasActive;
        IPointer? egressPointer;
        lock (_mouseCaptureStateLock)
        {
            wasActive = _mouseCaptureActive;
            _mouseCaptureActive = false;
            egressPointer = _mouseCapturePointer;
            _mouseCapturePointer = null;
            _mousePadAccumX = 0;
            _mousePadAccumY = 0;
            _mousePadPrimaryDown = false;
            _mousePadSecondaryDown = false;
        }

        egressPointer?.Capture(null);
        ShowCursor();
        if (WindowState == WindowState.FullScreen)
            StartCursorHideTimer();

        if (updateStatus && wasActive)
            StatusText.Text = "PSX mouse capture released.";
    }

    private void ConsumePsxMousePadState(
        out bool left,
        out bool right,
        out bool up,
        out bool down,
        out bool primaryDown,
        out bool secondaryDown,
        out bool active)
    {
        lock (_mouseCaptureStateLock)
        {
            active = _mouseCaptureActive;
            left = false;
            right = false;
            up = false;
            down = false;

            if (_mousePadAccumX <= -1.0)
            {
                left = true;
                _mousePadAccumX = Math.Min(_mousePadAccumX + 1.0, 0.0);
            }
            else if (_mousePadAccumX >= 1.0)
            {
                right = true;
                _mousePadAccumX = Math.Max(_mousePadAccumX - 1.0, 0.0);
            }

            if (_mousePadAccumY <= -1.0)
            {
                up = true;
                _mousePadAccumY = Math.Min(_mousePadAccumY + 1.0, 0.0);
            }
            else if (_mousePadAccumY >= 1.0)
            {
                down = true;
                _mousePadAccumY = Math.Max(_mousePadAccumY - 1.0, 0.0);
            }

            primaryDown = _mousePadPrimaryDown;
            secondaryDown = _mousePadSecondaryDown;
        }
    }

    private void ToggleFullScreen()
    {
        if (WindowState == WindowState.FullScreen)
        {
            WindowState = _prevWindowState == WindowState.FullScreen
                ? WindowState.Normal
                : _prevWindowState;
            ApplyFullScreenLayout(false);
            StopCursorHideTimer();
            ShowCursor();
            return;
        }

        _prevWindowState = WindowState;
        WindowState = WindowState.FullScreen;
        ApplyFullScreenLayout(true);
        StartCursorHideTimer();
    }

    private void StartCursorHideTimer()
    {
        StopCursorHideTimer();
        _cursorHideTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) =>
        {
            if (WindowState == WindowState.FullScreen && !_cursorHidden)
            {
                HideCursor();
            }
        });
        _cursorHideTimer.Start();
    }

    private void StopCursorHideTimer()
    {
        _cursorHideTimer?.Stop();
        _cursorHideTimer = null;
    }

    private void ResetCursorHideTimer()
    {
        if (WindowState == WindowState.FullScreen && _cursorHideTimer != null)
        {
            _cursorHideTimer.Stop();
            _cursorHideTimer.Start();
        }
    }

    private void HideCursor()
    {
        if (!_cursorHidden)
        {
            Cursor = new Cursor(StandardCursorType.None);
            _cursorHidden = true;
        }
    }

    private void ShowCursor()
    {
        if (_cursorHidden)
        {
            Cursor = Cursor.Default;
            _cursorHidden = false;
        }
    }

    private void OnWindowPropertyChanged(object? sender, Avalonia.AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty)
        {
            if (WindowState != WindowState.FullScreen)
            {
                StopCursorHideTimer();
                ShowCursor();
            }
            else
            {
                StartCursorHideTimer();
            }
        }
    }

    private void ApplyFullScreenLayout(bool fullScreen)
    {
        if (RootGrid == null || ScreenBorder == null)
            return;

        if (TopControlsScaler != null)
            TopControlsScaler.IsVisible = !fullScreen;
        else if (TopControlsPanel != null)
            TopControlsPanel.IsVisible = !fullScreen;

        if (InfoPanelScaler != null)
            InfoPanelScaler.IsVisible = !fullScreen;
        else if (InfoPanel != null)
            InfoPanel.IsVisible = !fullScreen;

        RootGrid.Margin = fullScreen ? new Thickness(0) : new Thickness(12);
        RootGrid.RowSpacing = fullScreen ? 0 : 12;
        RootGrid.ColumnSpacing = fullScreen ? 0 : 12;

        ScreenBorder.Padding = fullScreen ? new Thickness(0) : new Thickness(10);
        ScreenBorder.CornerRadius = fullScreen ? new CornerRadius(0) : new CornerRadius(8);
        Grid.SetRow(ScreenBorder, fullScreen ? 0 : 1);
        Grid.SetColumn(ScreenBorder, fullScreen ? 0 : 1);
        Grid.SetRowSpan(ScreenBorder, fullScreen ? 2 : 1);
        Grid.SetColumnSpan(ScreenBorder, fullScreen ? 2 : 1);
    }

    private void UpdateUiScaleForCurrentScreen()
    {
        double nextScale = DetermineUiScale(GetCurrentScreen());
        if (Math.Abs(nextScale - _uiScale) < 0.001)
            return;

        _uiScale = nextScale;
        ApplyUiScale();
    }

    private Screen? GetCurrentScreen()
    {
        try
        {
            return Screens?.ScreenFromWindow(this) ?? Screens?.Primary;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    private static double DetermineUiScale(Screen? screen)
    {
        if (screen == null)
            return DefaultUiScale;

        PixelRect bounds = screen.WorkingArea.Width > 0 && screen.WorkingArea.Height > 0
            ? screen.WorkingArea
            : screen.Bounds;
        int longSide = Math.Max(bounds.Width, bounds.Height);
        int shortSide = Math.Min(bounds.Width, bounds.Height);

        if (longSide >= UltraDensityWidthThreshold && shortSide >= UltraDensityHeightThreshold)
            return UltraDensityUiScale;
        if (longSide >= HighDensityWidthThreshold && shortSide >= HighDensityHeightThreshold)
            return HighDensityUiScale;

        return DefaultUiScale;
    }

    private void ApplyUiScale()
    {
        ApplyScaleTransform(TopControlsScaler, _uiScale);
        ApplyScaleTransform(InfoPanelScaler, _uiScale);
    }

    private static void ApplyScaleTransform(LayoutTransformControl? control, double uiScale)
    {
        if (control == null)
            return;

        control.LayoutTransform = Math.Abs(uiScale - DefaultUiScale) < 0.001
            ? null
            : new ScaleTransform(uiScale, uiScale);
    }

    private static double ScaleDialogSize(double value, double uiScale) => Math.Round(value * uiScale);

    private static Control WrapDialogForUiScale(Control content, double uiScale)
    {
        if (Math.Abs(uiScale - DefaultUiScale) < 0.001)
            return content;

        return new LayoutTransformControl
        {
            LayoutTransform = new ScaleTransform(uiScale, uiScale),
            Child = content
        };
    }

    private async void OnOpenRom(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        string? initialPickerPath = !string.IsNullOrWhiteSpace(_romPath) ? _romPath : _romLibraryPath;
        var dialog = new RomPickerDialog(
            initialPickerPath,
            _romLibraryPath,
            _uiScale,
            GetRomPickerStats,
            _romPickerSortIndex,
            _romPickerStarsFilterIndex);
        bool selected = await dialog.ShowDialog<bool>(this);
        bool romLibraryChanged = !string.Equals(_romLibraryPath, dialog.RomLibraryPath, StringComparison.OrdinalIgnoreCase);
        bool romPickerViewChanged =
            _romPickerSortIndex != dialog.SortIndex ||
            _romPickerStarsFilterIndex != dialog.StarsFilterIndex;
        _romPickerSortIndex = NormalizeRomPickerSortIndex(dialog.SortIndex);
        _romPickerStarsFilterIndex = NormalizeRomPickerStarsFilterIndex(dialog.StarsFilterIndex);
        if (romLibraryChanged)
        {
            _romLibraryPath = dialog.RomLibraryPath;
            RomPickerDialog.StartBackgroundBootCoverDeltaSync(_romLibraryPath);
        }
        if (!selected || string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            if (romLibraryChanged || romPickerViewChanged)
                SaveSettings();
            return;
        }

        _romPath = dialog.SelectedPath;
        RomPathText.Text = _romPath;
        ApplyPsxSbiSelectionForRom(_romPath);
        AddRecentRom(_romPath);
        RefreshAutoFireUi();
        StatusText.Text = "Starting selected ROM";
        SaveSettings();
        OnStart(null, null);
    }

    private void OnMoomesaQuickStart(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (!File.Exists(MoomesaQuickStartPath))
        {
            StatusText.Text = $"Moo Mesa ROM missing: {MoomesaQuickStartPath}";
            return;
        }

        _romPath = MoomesaQuickStartPath;
        RomPathText.Text = _romPath;
        ApplyPsxSbiSelectionForRom(_romPath);
        AddRecentRom(_romPath);
        RefreshAutoFireUi();
        StatusText.Text = "Starting Cowboys of Moo Mesa";
        SaveSettings();
        OnStart(null, null);
    }

    private async void OnSelectPsxBios(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        IStorageFolder? startFolder = null;
        if (!string.IsNullOrWhiteSpace(_psxBiosPath))
        {
            string? folderPath = Path.GetDirectoryName(_psxBiosPath);
            if (!string.IsNullOrWhiteSpace(folderPath))
                startFolder = await StorageProvider.TryGetFolderFromPathAsync(folderPath);
        }

        var options = new FilePickerOpenOptions
        {
            Title = "Select PSX BIOS (SCPH1001.BIN)",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("PSX BIOS")
                {
                    Patterns = new[] { "*.bin", "*.BIN", "*.*" }
                }
            }
        };

        if (startFolder != null)
            options.SuggestedStartLocation = startFolder;

        var files = await StorageProvider.OpenFilePickerAsync(options);
        if (files.Count == 0)
            return;

        _psxBiosPath = files[0].TryGetLocalPath();
        PsxAdapter.BiosPath = _psxBiosPath;
        if (PsxBiosPathText != null)
            PsxBiosPathText.Text = _psxBiosPath ?? files[0].Name;
        StatusText.Text = "PSX BIOS selected";
        SaveSettings();
    }

    private async void OnSelectGbaBios(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        IStorageFolder? startFolder = null;
        if (!string.IsNullOrWhiteSpace(_gbaBiosPath))
        {
            string? folderPath = Path.GetDirectoryName(_gbaBiosPath);
            if (!string.IsNullOrWhiteSpace(folderPath))
                startFolder = await StorageProvider.TryGetFolderFromPathAsync(folderPath);
        }

        if (startFolder == null)
        {
            string biosDirectory = Path.Combine(Directory.GetCurrentDirectory(), "bios");
            if (Directory.Exists(biosDirectory))
                startFolder = await StorageProvider.TryGetFolderFromPathAsync(biosDirectory);
        }

        var options = new FilePickerOpenOptions
        {
            Title = "Select GBA BIOS (gba_bios.bin)",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("GBA BIOS")
                {
                    Patterns = new[] { "*.bin", "*.BIN", "*.rom", "*.ROM", "*.*" }
                }
            }
        };

        if (startFolder != null)
            options.SuggestedStartLocation = startFolder;

        var files = await StorageProvider.OpenFilePickerAsync(options);
        if (files.Count == 0)
            return;

        _gbaBiosPath = files[0].TryGetLocalPath();
        GbaAdapter.BiosPath = _gbaBiosPath;
        if (GbaBiosPathText != null)
            GbaBiosPathText.Text = _gbaBiosPath ?? files[0].Name;
        StatusText.Text = "GBA BIOS selected";
        SaveSettings();
    }

    private async void OnSelectPsxSbi(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_romPsxSbiKey))
        {
            StatusText.Text = "Select a PSX ROM first.";
            return;
        }

        IStorageFolder? startFolder = null;
        string? currentPath = !string.IsNullOrWhiteSpace(_psxSbiPath) ? _psxSbiPath : _romPath;
        if (!string.IsNullOrWhiteSpace(currentPath))
        {
            string? folderPath = Path.GetDirectoryName(currentPath);
            if (!string.IsNullOrWhiteSpace(folderPath))
                startFolder = await StorageProvider.TryGetFolderFromPathAsync(folderPath);
        }

        var options = new FilePickerOpenOptions
        {
            Title = "Select PSX SBI / subchannel patch",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("PSX SBI")
                {
                    Patterns = new[] { "*.sbi", "*.SBI", "*.lsd", "*.LSD" }
                }
            }
        };

        if (startFolder != null)
            options.SuggestedStartLocation = startFolder;
        if (!string.IsNullOrWhiteSpace(currentPath))
            options.SuggestedFileName = Path.GetFileName(currentPath);

        var files = await StorageProvider.OpenFilePickerAsync(options);
        if (files.Count == 0)
            return;

        string? localPath = files[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(localPath))
        {
            StatusText.Text = "PSX SBI must be a local file.";
            return;
        }

        _romPsxSbiPaths[_romPsxSbiKey] = localPath;
        SetEffectivePsxSbiPath(localPath);
        SaveSettings();
        StatusText.Text = "PSX SBI saved for this ROM; reload disc to apply.";
    }

    private async void OnSelectPceBios(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        IStorageFolder? startFolder = null;
        if (!string.IsNullOrWhiteSpace(_pceBiosPath))
        {
            string? folderPath = Path.GetDirectoryName(_pceBiosPath);
            if (!string.IsNullOrWhiteSpace(folderPath))
                startFolder = await StorageProvider.TryGetFolderFromPathAsync(folderPath);
        }

        var options = new FilePickerOpenOptions
        {
            Title = "Select PCE CD BIOS/System Card",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("PCE BIOS")
                {
                    Patterns = new[] { "*.pce", "*.PCE", "*.bin", "*.BIN", "*.*" }
                }
            }
        };

        if (startFolder != null)
            options.SuggestedStartLocation = startFolder;

        var files = await StorageProvider.OpenFilePickerAsync(options);
        if (files.Count == 0)
            return;

        _pceBiosPath = files[0].TryGetLocalPath();
        PceCdAdapter.BiosPath = _pceBiosPath;
        if (PceBiosPathText != null)
            PceBiosPathText.Text = _pceBiosPath ?? files[0].Name;
        StatusText.Text = "PCE BIOS selected";
        SaveSettings();
    }

    private async void OnSelectNeoGeoBios(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        IStorageFolder? startFolder = null;
        if (!string.IsNullOrWhiteSpace(_neoGeoBiosPath))
        {
            string? folderPath = Path.GetDirectoryName(_neoGeoBiosPath);
            if (!string.IsNullOrWhiteSpace(folderPath))
                startFolder = await StorageProvider.TryGetFolderFromPathAsync(folderPath);
        }

        if (startFolder == null && !string.IsNullOrWhiteSpace(NeoGeoAdapter.DefaultMameRomDirectory))
        {
            string mameRoms = NeoGeoAdapter.DefaultMameRomDirectory!;
            if (Directory.Exists(mameRoms))
                startFolder = await StorageProvider.TryGetFolderFromPathAsync(mameRoms);
        }

        var options = new FilePickerOpenOptions
        {
            Title = "Select Neo Geo BIOS (neogeo.zip)",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Neo Geo BIOS")
                {
                    Patterns = new[] { "neogeo.zip", "*.zip", "*.7z", "*.*" }
                }
            }
        };

        if (startFolder != null)
            options.SuggestedStartLocation = startFolder;

        var files = await StorageProvider.OpenFilePickerAsync(options);
        if (files.Count == 0)
            return;

        _neoGeoBiosPath = files[0].TryGetLocalPath();
        NeoGeoAdapter.BiosPath = _neoGeoBiosPath;
        if (NeoGeoBiosPathText != null)
            NeoGeoBiosPathText.Text = _neoGeoBiosPath ?? files[0].Name;
        StatusText.Text = "Neo Geo BIOS selected";
        SaveSettings();
    }

    private async void OnSelectPgmBios(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        IStorageFolder? startFolder = null;
        if (!string.IsNullOrWhiteSpace(_pgmBiosPath))
        {
            string? folderPath = Path.GetDirectoryName(_pgmBiosPath);
            if (!string.IsNullOrWhiteSpace(folderPath))
                startFolder = await StorageProvider.TryGetFolderFromPathAsync(folderPath);
        }

        if (startFolder == null)
        {
            const string defaultBiosDirectory = "/home/nichlas/roms/bios";
            if (Directory.Exists(defaultBiosDirectory))
                startFolder = await StorageProvider.TryGetFolderFromPathAsync(defaultBiosDirectory);
        }

        var options = new FilePickerOpenOptions
        {
            Title = "Select PGM BIOS (pgm.zip)",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("PGM BIOS")
                {
                    Patterns = new[] { "pgm.zip", "*.zip", "*.7z", "*.*" }
                }
            }
        };

        if (startFolder != null)
            options.SuggestedStartLocation = startFolder;

        var files = await StorageProvider.OpenFilePickerAsync(options);
        if (files.Count == 0)
            return;

        string? selectedPath = files[0].TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(selectedPath))
            McsArcadeAdapter.ValidatePgmBiosArchive(selectedPath);

        _pgmBiosPath = selectedPath;
        McsArcadeAdapter.PgmBiosPath = _pgmBiosPath;
        if (PgmBiosPathText != null)
            PgmBiosPathText.Text = _pgmBiosPath ?? files[0].Name;
        StatusText.Text = "PGM BIOS selected";
        SaveSettings();
    }

    private void OnClearPceBios(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _pceBiosPath = null;
        PceCdAdapter.BiosPath = null;
        if (PceBiosPathText != null)
            PceBiosPathText.Text = "(auto: ./bios/syscard*.pce|.bin)";
        StatusText.Text = "PCE BIOS cleared";
        SaveSettings();
    }

    private void OnClearNeoGeoBios(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _neoGeoBiosPath = null;
        NeoGeoAdapter.BiosPath = null;
        if (NeoGeoBiosPathText != null)
            NeoGeoBiosPathText.Text = "(auto: ~/mame/roms/neogeo.zip)";
        StatusText.Text = "Neo Geo BIOS cleared";
        SaveSettings();
    }

    private void OnClearPgmBios(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _pgmBiosPath = null;
        McsArcadeAdapter.PgmBiosPath = null;
        if (PgmBiosPathText != null)
            PgmBiosPathText.Text = "(auto: ~/roms/bios/pgm.zip)";
        StatusText.Text = "PGM BIOS cleared";
        SaveSettings();
    }

    private void OnClearGbaBios(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _gbaBiosPath = null;
        GbaAdapter.BiosPath = null;
        if (GbaBiosPathText != null)
            GbaBiosPathText.Text = "(auto: ./bios/gba_bios.bin)";
        StatusText.Text = "GBA BIOS cleared";
        SaveSettings();
    }

    private void OnClearPsxBios(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _psxBiosPath = null;
        PsxAdapter.BiosPath = null;
        if (PsxBiosPathText != null)
            PsxBiosPathText.Text = "(none)";
        StatusText.Text = "PSX BIOS cleared";
        SaveSettings();
    }

    private void OnClearPsxSbi(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_romPsxSbiKey))
        {
            StatusText.Text = "Select a PSX ROM first.";
            return;
        }

        _romPsxSbiPaths.Remove(_romPsxSbiKey);
        SetEffectivePsxSbiPath(null);
        SaveSettings();
        StatusText.Text = "PSX SBI cleared for this ROM; reload disc to apply.";
    }

    private void ApplyPsxSbiSelectionForRom(string? romPath)
    {
        _romPsxSbiKey = GetPsxSbiRomKey(romPath);
        if (!string.IsNullOrWhiteSpace(_romPsxSbiKey) &&
            _romPsxSbiPaths.TryGetValue(_romPsxSbiKey, out string? path) &&
            !string.IsNullOrWhiteSpace(path))
        {
            SetEffectivePsxSbiPath(path);
            return;
        }

        SetEffectivePsxSbiPath(null);
    }

    private void SetEffectivePsxSbiPath(string? path)
    {
        _psxSbiPath = string.IsNullOrWhiteSpace(path) ? null : path;
        PsxAdapter.SubchannelPatchPath = _psxSbiPath;
        if (PsxSbiPathText != null)
            PsxSbiPathText.Text = _psxSbiPath ?? "(none)";
    }

    private static string? GetPsxSbiRomKey(string? romPath)
    {
        if (string.IsNullOrWhiteSpace(romPath) || !IsPsxRom(romPath))
            return null;

        try
        {
            return Path.GetFullPath(romPath);
        }
        catch
        {
            return romPath;
        }
    }

    private async void OnShowSnesSpecialRomSettings(object? sender, RoutedEventArgs e)
    {
        Window? dialog = null;
        var root = new StackPanel { Spacing = 12, Margin = new Thickness(16) };
        root.Children.Add(new TextBlock
        {
            Text = "SNES Special ROMs",
            FontSize = 18,
            FontWeight = Avalonia.Media.FontWeight.Bold
        });

        var intro = new TextBlock
        {
            Text = "Saved paths override env vars and the built-in fallback lookup. Leave a chip empty to keep automatic lookup.",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        intro.Classes.Add("muted");
        root.Children.Add(intro);

        foreach (SnesSpecialRomDefinition definition in s_snesSpecialRomDefinitions)
        {
            var card = new Border { Padding = new Thickness(10, 8) };
            card.Classes.Add("option-card");

            var stack = new StackPanel { Spacing = 6 };
            stack.Children.Add(new TextBlock
            {
                Text = definition.DisplayName,
                FontWeight = Avalonia.Media.FontWeight.Bold
            });

            if (!string.IsNullOrWhiteSpace(definition.Note))
            {
                var note = new TextBlock
                {
                    Text = definition.Note,
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap
                };
                note.Classes.Add("muted");
                stack.Children.Add(note);
            }

            var pathText = new TextBlock
            {
                Text = GetSnesSpecialRomDisplayText(definition),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            pathText.Classes.Add("muted");
            stack.Children.Add(pathText);

            var buttons = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6 };
            var browseButton = new Button { Content = "Browse..." };
            browseButton.Click += async (_, _) =>
            {
                string? selectedPath = await PickSnesSpecialRomPathAsync(definition);
                if (string.IsNullOrWhiteSpace(selectedPath))
                    return;

                SetSnesSpecialRomPath(definition.Key, selectedPath);
                pathText.Text = GetSnesSpecialRomDisplayText(definition);
            };

            var clearButton = new Button { Content = "Clear" };
            clearButton.Classes.Add("ghost");
            clearButton.Click += (_, _) =>
            {
                SetSnesSpecialRomPath(definition.Key, null);
                pathText.Text = GetSnesSpecialRomDisplayText(definition);
            };

            buttons.Children.Add(browseButton);
            buttons.Children.Add(clearButton);
            stack.Children.Add(buttons);
            card.Child = stack;
            root.Children.Add(card);
        }

        var closeButton = new Button
        {
            Content = "Close",
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            MinWidth = 88
        };
        closeButton.Click += (_, _) => dialog?.Close();
        root.Children.Add(closeButton);

        dialog = new Window
        {
            Title = "SNES Special ROMs",
            Width = ScaleDialogSize(720, _uiScale),
            Height = ScaleDialogSize(580, _uiScale),
            Background = new SolidColorBrush(Color.Parse("#0F1216")),
            Content = WrapDialogForUiScale(new ScrollViewer { Content = root }, _uiScale),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        await dialog.ShowDialog(this);
    }

    private string GetSnesSpecialRomDisplayText(SnesSpecialRomDefinition definition)
    {
        if (_snesSpecialRomPaths.TryGetValue(definition.Key, out string? path) && !string.IsNullOrWhiteSpace(path))
            return path;

        return "(automatic lookup: env var and fallback paths remain available)";
    }

    private async Task<string?> PickSnesSpecialRomPathAsync(SnesSpecialRomDefinition definition)
    {
        if (StorageProvider == null)
            return null;

        string? currentPath = null;
        if (_snesSpecialRomPaths.TryGetValue(definition.Key, out string? configuredPath) &&
            !string.IsNullOrWhiteSpace(configuredPath))
        {
            currentPath = configuredPath;
        }
        else if (!string.IsNullOrWhiteSpace(_romPath))
        {
            currentPath = _romPath;
        }

        IStorageFolder? startFolder = null;
        if (!string.IsNullOrWhiteSpace(currentPath))
        {
            string? folderPath = Path.GetDirectoryName(currentPath);
            if (!string.IsNullOrWhiteSpace(folderPath))
                startFolder = await StorageProvider.TryGetFolderFromPathAsync(folderPath);
        }

        var options = new FilePickerOpenOptions
        {
            Title = $"Select {definition.DisplayName} ROM",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType($"{definition.DisplayName} ROM")
                {
                    Patterns = new[] { "*.bin", "*.BIN", "*.rom", "*.ROM" }
                }
            }
        };

        if (startFolder != null)
            options.SuggestedStartLocation = startFolder;
        if (!string.IsNullOrWhiteSpace(currentPath))
            options.SuggestedFileName = Path.GetFileName(currentPath);

        var files = await StorageProvider.OpenFilePickerAsync(options);
        if (files.Count == 0)
            return null;

        string? localPath = files[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(localPath))
        {
            StatusText.Text = $"{definition.DisplayName}: only local files are supported.";
            return null;
        }

        return localPath;
    }

    private void SetSnesSpecialRomPath(string key, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            _snesSpecialRomPaths.Remove(key);
        else
            _snesSpecialRomPaths[key] = path;

        ApplySnesSpecialRomOverrides();
        SaveSettings();
        StatusText.Text = string.IsNullOrWhiteSpace(path)
            ? $"{key} special ROM override cleared; reload SNES ROM to apply."
            : $"{key} special ROM override saved; reload SNES ROM to apply.";
    }

    private void ApplySnesSpecialRomOverrides()
    {
        foreach (SnesSpecialRomDefinition definition in s_snesSpecialRomDefinitions)
        {
            _snesSpecialRomPaths.TryGetValue(definition.Key, out string? path);
            KSNES.ROM.ROM.SetSpecialRomOverride(definition.EnvironmentVariable, path);
        }
    }

    private void OnPsxAnalogPadToggle(object? sender, RoutedEventArgs e)
    {
        _psxAnalogControllerEnabled = PsxAnalogPadCheck?.IsChecked != false;
        PsxAdapter.AnalogControllerEnabled = _psxAnalogControllerEnabled;
        if (_core is PsxAdapter psx)
            psx.SetAnalogControllerEnabled(_psxAnalogControllerEnabled);
        SaveSettings();
    }

    private void OnPsxFastLoadToggle(object? sender, RoutedEventArgs e)
    {
        _psxFastLoadEnabled = PsxFastLoadCheck?.IsChecked == true;
        PsxAdapter.FastLoadEnabled = _psxFastLoadEnabled;
        if (_core is PsxAdapter psx)
            psx.SetFastLoadEnabled(_psxFastLoadEnabled);
        SaveSettings();
    }

    private void OnPsxSuperFastBootToggle(object? sender, RoutedEventArgs e)
    {
        _psxSuperFastBootEnabled = PsxSuperFastBootCheck?.IsChecked == true;
        PsxAdapter.SuperFastBootEnabled = _psxSuperFastBootEnabled;
        if (_core is PsxAdapter psx)
            psx.SetSuperFastBootEnabled(_psxSuperFastBootEnabled);
        StatusText.Text = "PSX superfast boot updated; reload disc to apply.";
        SaveSettings();
    }

    private void OnInsertCoin(object? sender, RoutedEventArgs e)
    {
        if (_core == null)
        {
            StatusText.Text = "Coin: no core running";
            return;
        }

        if (!IsArcadeInputCore(_core))
        {
            StatusText.Text = "Coin: current core is not arcade";
            return;
        }

        Interlocked.Exchange(ref _coinPulseFrames, 2);
        StatusText.Text = "Coin inserted";
    }

    private bool ConsumeCoinPulseFrame()
    {
        while (true)
        {
            int frames = Volatile.Read(ref _coinPulseFrames);
            if (frames <= 0)
                return false;
            if (Interlocked.CompareExchange(ref _coinPulseFrames, frames - 1, frames) == frames)
                return true;
        }
    }

    private async void OnStart(object? sender, Avalonia.Interactivity.RoutedEventArgs? e)
    {
        try
        {
            Console.WriteLine($"[UI] Start clicked. romPath='{_romPath}' exists={(!string.IsNullOrWhiteSpace(_romPath) && File.Exists(_romPath))}");
            int startGeneration = Interlocked.Increment(ref _startGeneration);
            Interlocked.Exchange(ref _coinPulseFrames, 0);
            if (await ShouldBlockSportTitleLaunchAsync())
                return;
            await _ambientMusicController.SetRomActiveAsync(true);
            EndTrackedPlaySession();
            ApplyPsxSbiSelectionForRom(_romPath);
            DeactivateMouseCapture(updateStatus: false);
            _timer.Stop();
            StopEmuLoop();
            // Deterministic restart: stop audio thread/sink before loading next ROM.
            // Prevents stale queued audio and startup races across ROM switches.
            StopAudioEngine();
            StopHeartbeat();
            ResetPresentationState(clearBitmap: true);
            DisposeCurrentCore();
            _frames = 0;
            _fpsSw.Restart();
            _earlyMagentaTimer.Restart();
            _earlyMagentaReported = false;
            _audioPullReady = false;
            PrepareCrtPowerIntroForStart();
            await _effectManager.TriggerEventAsync("rom_start", RootGrid);

            // välj core
            if (UseDummyCoreCheck.IsChecked == true)
            {
                _core = new DummyCore();
                _core.Reset();
                StatusText.Text = "Running (Dummy)";
            }

            else
            {
                IEmulatorCore createdCore = CreateCoreForRom(_romPath);
                _core = createdCore;
                Console.WriteLine($"[UI] Core created ({_core.GetType().Name}).");
                ApplyMasterVolumeToCore();
                ApplyAudioMixToCore();
                if (_core is MdTracerAdapter)
                {
                    ApplyDefaultCpuCyclesPerLine();
                    if (_core is MdTracerAdapter smsAdapter)
                        smsAdapter.SetShowSmsOverscan(_smsOverscanEnabled);
                }
                else if (_core is EutherDrive.Core.SegaCd.SegaCdAdapter segaCd)
                {
                    PrepareSegaCdOptionsForRom(_romPath, segaCd.DiscInfo);
                    ApplySegaCdOptionsToCore(segaCd);
                }

                if (!string.IsNullOrWhiteSpace(_romPath))
                {
                    Console.WriteLine($"[UI] Loading ROM: {_romPath}");
                    StartRomLog();
                    _timer.Stop();

                    if (_core is MdTracerAdapter m)
                    {
                        m.PowerCycleAndLoadRom(_romPath);
                        // Hard-reset MD audio state after load to avoid stale/cold-start tone artifacts.
                        m.HardFlushAudioState();
                        Console.WriteLine("[UI] ROM loaded into core.");
                        _audioPullReady = true;
                        PrimePullAudio();

                        // Auto-load savestate slot 1 if flag is set
                        if (Environment.GetEnvironmentVariable("EUTHERDRIVE_LOAD_SLOT1_ON_BOOT") == "1")
                        {
                            try
                            {
                                _savestateService.Load(m, 1);
                                StatusText.Text = "Loaded savestate slot 1";
                            }
                            catch (Exception ex)
                            {
                                StatusText.Text = $"Savestate load failed: {ex.Message}";
                            }
                        }

                        // Visa i UI direkt (snabbast att se)
                        UpdateRomInfo(m.RomInfo);
                        ApplyFrameRateModeToCore(resetIfRunning: false);

                        // OCH i terminal (om du kör från terminal)
                        Console.WriteLine(m.RomInfo.Summary);
                        AddRecentRom(_romPath);
                        BeginTrackedPlaySession(_romPath);
                    }
                    else
                    {
                        await LoadRomIntoCoreAsync(createdCore, _romPath);
                        if (startGeneration != Volatile.Read(ref _startGeneration) || !ReferenceEquals(createdCore, _core))
                        {
                            Console.WriteLine("[UI] Ignoring stale ROM load result.");
                            if (!ReferenceEquals(createdCore, _core) && createdCore is IDisposable disposableCreatedCore)
                                disposableCreatedCore.Dispose();
                            return;
                        }
                        if (_core is SnesAdapter snes)
                        {
                            UpdateSnesRomInfo(snes);
                            Console.WriteLine(snes.RomSummary ?? "SNES ROM loaded.");
                        }
                        else if (_core is GbaAdapter gba)
                        {
                            UpdateGbaRomInfo(_romPath, gba);
                            Console.WriteLine(gba.RomSummary ?? "GBA ROM loaded.");
                        }
                        else if (_core is GbAdapter gb)
                        {
                            UpdateGbRomInfo(_romPath, gb);
                            Console.WriteLine(gb.RomSummary ?? "GB ROM loaded.");
                        }
                        else if (_core is SmsGgAdapter sms)
                        {
                            UpdateRomInfo(sms.RomInfo);
                            Console.WriteLine(sms.RomSummary ?? "SMS/GG ROM loaded.");
                        }
                        else if (_core is NesAdapter nes)
                        {
                            UpdateNesRomInfo(nes);
                            Console.WriteLine(nes.RomSummary ?? "NES ROM loaded.");
                        }
                        else if (_core is PsxAdapter)
                        {
                            UpdatePsxRomInfo(_romPath);
                        }
                        else if (_core is N64Adapter n64)
                        {
                            UpdateN64RomInfo(_romPath, n64);
                        }
                        else if (_core is EutherDrive.Core.SegaCd.SegaCdAdapter segaCd)
                        {
                            UpdateSegaCdRomInfo(segaCd, _romPath);
                        }
                        else if (_core is EutherDrive.Core.Sega32XAdapter s32x)
                        {
                            UpdateSega32XRomInfo(s32x);
                            Console.WriteLine(s32x.RomSummary ?? "32X ROM loaded.");
                        }
                        else if (_core is Deco32Adapter deco32)
                        {
                            UpdateDeco32RomInfo(_romPath, deco32);
                            Console.WriteLine("Data East Deco32 ROM loaded.");
                        }
                        else if (_core is BoogwingAdapter boogwing)
                        {
                            UpdateRomInfo(new RomInfo
                            {
                                Summary = $"Data East Boogie Wings: {Path.GetFileName(_romPath)}",
                                ExtraInfo = boogwing.DebugSummary
                            });
                            Console.WriteLine(boogwing.DebugSummary);
                        }
                        else if (_core is EutherDrive.Core.Arcade.DataEast.Hshavoc.HshavocAdapter hshavoc)
                        {
                            UpdateRomInfo(hshavoc.RomInfo);
                            Console.WriteLine(hshavoc.RomInfo.Summary);
                        }
                        else if (_core is NeoGeoAdapter neoGeo)
                        {
                            UpdateRomInfo(neoGeo.RomInfo);
                            Console.WriteLine(neoGeo.RomInfo.Summary);
                        }
                        else if (_core is OutZoneAdapter outZone)
                        {
                            UpdateRomInfo(outZone.RomInfo);
                            Console.WriteLine(outZone.RomInfo.Summary);
                        }
                        _audioPullReady = true;
                        PrimePullAudio();
                        AddRecentRom(_romPath);
                        BeginTrackedPlaySession(_romPath);
                    }
                }
                else
                {
                    StatusText.Text = "No ROM selected";
                }

                // LoadRom() kallar Reset() redan i vår adapter.
                // Så du behöver inte _core.Reset() här.
            }

            _savestateViewModel.Refresh();
            RefreshAutoFireUi();
            ApplyFrameRateModeToCore(resetIfRunning: false);
            StartAudioEngineIfEnabled();
            if (_audioEngine != null)
            {
                _audioOutput?.Dispose();
                _audioOutput = null;
                StatusText.Text = "Audio engine ready";
            }
            else
            {
                _audioOutput?.Dispose();
                
                // Test: Use NullAudioSink to debug audio sync issues
                bool useNullAudio = Environment.GetEnvironmentVariable("EUTHERDRIVE_NULL_AUDIO") == "1";
                if (useNullAudio)
                {
                    _audioOutput = new NullAudioSink();
                    StatusText.Text = "Null audio (debug)";
                }
                else
                {
                    _audioOutput = OpenAlAudioOutput.TryCreate();
                    StatusText.Text = _audioOutput is null
                        ? "Audio output unavailable"
                        : "Audio output ready";
                }
            }


            // skapa bitmap utifrån core-storlek
            EnsureBitmapFromCore();
            if (!_crtPowerIntroPending && SplashImage != null && !string.IsNullOrWhiteSpace(_romPath))
                SplashImage.IsVisible = false;
            StartHeartbeat();

            StartEmuLoop();
            _timer.Start();
            Focus();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Start failed: {ex.Message}";
            TryUpdateNesRomInfoOnFailure(_romPath);
            LogException(ex, "Start");
            _audioPullReady = false;
            StopCrtPowerIntro(revealContent: false, showSplash: true);
            await _ambientMusicController.SetRomActiveAsync(false);
        }
    }

    private async Task LoadRomIntoCoreAsync(IEmulatorCore core, string romPath)
    {
        if (core is EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter gauntlet)
        {
            StatusText.Text = "Gauntlet initializing...";
            Console.WriteLine("[UI] Loading Gauntlet ROM on worker thread.");
            await Task.Run(() =>
            {
                core.LoadRom(romPath);
                LoadGauntletBringupSnapshotIfRequested(gauntlet);
            });
            Console.WriteLine("[UI] Gauntlet ROM loaded into core.");
            return;
        }

        core.LoadRom(romPath);
    }

    private static void LoadGauntletBringupSnapshotIfRequested(
        EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter adapter)
    {
        string? snapshotPath = Environment.GetEnvironmentVariable(
            "EUTHERDRIVE_GAUNTDL_UI_WARMUP_STATE");
        if (string.IsNullOrWhiteSpace(snapshotPath))
            return;

        snapshotPath = Path.GetFullPath(snapshotPath);
        if (!File.Exists(snapshotPath))
            throw new FileNotFoundException("Gauntlet UI warm snapshot was not found", snapshotPath);

        if (!int.TryParse(
                Environment.GetEnvironmentVariable("EUTHERDRIVE_GAUNTDL_UI_WARMUP_FRAMES"),
                out int frames) || frames < 0)
        {
            throw new InvalidOperationException(
                "EUTHERDRIVE_GAUNTDL_UI_WARMUP_FRAMES must match the snapshot frame number");
        }

        int cpuStepsPerFrame = 60_000;
        string? configuredCpuSteps = Environment.GetEnvironmentVariable(
            "EUTHERDRIVE_GAUNTDL_CPU_STEPS_PER_FRAME");
        if (!string.IsNullOrWhiteSpace(configuredCpuSteps) &&
            (!int.TryParse(configuredCpuSteps, out cpuStepsPerFrame) || cpuStepsPerFrame <= 0))
        {
            throw new InvalidOperationException(
                "EUTHERDRIVE_GAUNTDL_CPU_STEPS_PER_FRAME must be a positive integer");
        }

        string probeAssemblyPath = Path.GetFullPath(
            Environment.GetEnvironmentVariable("EUTHERDRIVE_GAUNTDL_PROBE_DLL") ??
            Path.Combine("tools", "GauntletProbe", "bin", "Release", "net8.0", "GauntletProbe.dll"));
        if (!File.Exists(probeAssemblyPath))
            throw new FileNotFoundException("GauntletProbe snapshot loader was not found", probeAssemblyPath);

        Assembly probeAssembly = Assembly.LoadFrom(probeAssemblyPath);
        MethodInfo loader = probeAssembly
            .GetTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.NonPublic))
            .Single(method =>
                method.Name.Contains("LoadWarmupSnapshot", StringComparison.Ordinal) &&
                method.GetParameters().Length == 5);
        bool ignoreCpuStepMismatch =
            EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter.IsTruthy(
                Environment.GetEnvironmentVariable(
                    "EUTHERDRIVE_GAUNTDL_UI_WARMUP_IGNORE_CPU_STEPS"));
        try
        {
            loader.Invoke(null, [adapter, snapshotPath, frames, cpuStepsPerFrame, ignoreCpuStepMismatch]);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw new InvalidOperationException(
                $"Could not load Gauntlet UI warm snapshot: {ex.InnerException.Message}",
                ex.InnerException);
        }

        Console.WriteLine(
            $"[UI] Gauntlet warm snapshot loaded: {snapshotPath} " +
            $"frame={frames} cpuStepsPerFrame={cpuStepsPerFrame} " +
            $"ignoreCpuStepMismatch={(ignoreCpuStepMismatch ? 1 : 0)}");
    }

    private async Task<bool> ShouldBlockSportTitleLaunchAsync()
    {
        string? matchedKeyword = GetMatchedSportTitleKeyword(_romPath);
        if (matchedKeyword == null)
            return false;

        if (!_allowDangerousSportTitles)
        {
            SportShieldDecision blockedDecision = await ShowSportTitleBlockedDialogAsync(matchedKeyword);
            if (blockedDecision == SportShieldDecision.TrustAndLaunch)
            {
                TrustCurrentSportTitle();
                StatusText.Text = "SportShield trusted this title permanently.";
                return false;
            }

            StatusText.Text = $"SportShield blocked launch ({matchedKeyword}).";
            return true;
        }

        SportShieldDecision warningDecision = await ShowSportTitleAllowedWarningDialogAsync(matchedKeyword);
        if (warningDecision == SportShieldDecision.TrustAndLaunch)
        {
            TrustCurrentSportTitle();
            StatusText.Text = "SportShield trusted this title permanently.";
            return false;
        }

        if (warningDecision != SportShieldDecision.Launch)
        {
            StatusText.Text = $"Sport title launch aborted ({matchedKeyword}).";
            return true;
        }

        StatusText.Text = $"Dangerous sport title allowed ({matchedKeyword}).";
        return false;
    }

    private string? GetMatchedSportTitleKeyword(string? romPath)
    {
        if (string.IsNullOrWhiteSpace(romPath) || _sportTitleKeywords.Count == 0)
            return null;

        string candidate;
        try
        {
            candidate = Path.GetFileNameWithoutExtension(romPath) ?? romPath;
        }
        catch
        {
            candidate = romPath;
        }

        string? normalizedTitle = NormalizeTrustedSportTitle(candidate);
        if (!string.IsNullOrWhiteSpace(normalizedTitle) && _trustedSportTitleExceptions.Contains(normalizedTitle))
            return null;

        foreach (string keyword in _sportTitleKeywords)
        {
            if (string.IsNullOrWhiteSpace(keyword))
                continue;

            if (candidate.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return keyword;
        }

        return null;
    }

    private static string? NormalizeTrustedSportTitle(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        string normalized = value.Trim();
        foreach (char ch in Path.GetInvalidFileNameChars())
            normalized = normalized.Replace(ch.ToString(), string.Empty, StringComparison.Ordinal);

        normalized = normalized.Replace('_', ' ');
        while (normalized.Contains("  ", StringComparison.Ordinal))
            normalized = normalized.Replace("  ", " ", StringComparison.Ordinal);

        return normalized.Trim().ToLowerInvariant();
    }

    private void TrustCurrentSportTitle()
    {
        string? title = NormalizeTrustedSportTitle(Path.GetFileNameWithoutExtension(_romPath ?? string.Empty));
        if (string.IsNullOrWhiteSpace(title))
            return;

        _trustedSportTitleExceptions.Add(title);
        SaveTrustedSportExceptions();
    }

    private async Task<SportShieldDecision> ShowSportTitleBlockedDialogAsync(string keyword)
    {
        Window? dialog = null;
        SportShieldDecision decision = SportShieldDecision.Cancel;
        var root = new StackPanel { Spacing = 12, Margin = new Thickness(16) };
        root.Children.Add(new TextBlock
        {
            Text = "SPORTSHIELD ALERT",
            FontSize = 22,
            FontWeight = FontWeight.Bold,
            Foreground = new SolidColorBrush(Color.Parse("#FF6B57"))
        });
        root.Children.Add(new TextBlock
        {
            Text = $"You are trying to start a sport title. This can harm your mind and make you dumb.\n\nMatched keyword: {keyword}\n\nYou can still trust this title permanently if SportShield got it wrong.",
            TextWrapping = TextWrapping.Wrap
        });

        var promiseCheck = new CheckBox
        {
            Content = "I hereby promise that this is not a sport title or anything adjacent."
        };
        root.Children.Add(promiseCheck);

        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8
        };

        var dismissButton = new Button { Content = "Fine", MinWidth = 90 };
        dismissButton.Click += (_, _) =>
        {
            decision = SportShieldDecision.Cancel;
            dialog?.Close(false);
        };

        var trustButton = new Button
        {
            Content = "Trust This Title",
            MinWidth = 140,
            IsEnabled = false
        };
        trustButton.Classes.Add("action");
        promiseCheck.IsCheckedChanged += (_, _) => trustButton.IsEnabled = promiseCheck.IsChecked == true;
        trustButton.Click += (_, _) =>
        {
            decision = SportShieldDecision.TrustAndLaunch;
            dialog?.Close(true);
        };

        buttons.Children.Add(dismissButton);
        buttons.Children.Add(trustButton);
        root.Children.Add(buttons);

        dialog = new Window
        {
            Title = "SportShield",
            Width = ScaleDialogSize(500, _uiScale),
            Height = ScaleDialogSize(340, _uiScale),
            CanResize = false,
            Background = new SolidColorBrush(Color.Parse("#1A0F11")),
            Content = WrapDialogForUiScale(root, _uiScale),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        await dialog.ShowDialog(this);
        return decision;
    }

    private async Task<SportShieldDecision> ShowSportTitleAllowedWarningDialogAsync(string keyword)
    {
        Window? dialog = null;
        SportShieldDecision decision = SportShieldDecision.Cancel;
        var root = new StackPanel { Spacing = 12, Margin = new Thickness(16) };
        root.Children.Add(new TextBlock
        {
            Text = "SPORT TITLE WARNING",
            FontSize = 22,
            FontWeight = FontWeight.Bold,
            Foreground = new SolidColorBrush(Color.Parse("#FFC857"))
        });
        root.Children.Add(new TextBlock
        {
            Text = $"Dangerous sport titles are enabled, but this launch is still not recommended.\n\nMatched keyword: {keyword}\n\nProceed only if you accept a measurable risk of sports exposure, or trust this title permanently if SportShield got it wrong.",
            TextWrapping = TextWrapping.Wrap
        });

        var promiseCheck = new CheckBox
        {
            Content = "I hereby promise that this is not a sport title or anything adjacent."
        };
        root.Children.Add(promiseCheck);

        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8
        };

        var cancelButton = new Button { Content = "Back Off", MinWidth = 96 };
        cancelButton.Click += (_, _) =>
        {
            decision = SportShieldDecision.Cancel;
            dialog?.Close(false);
        };
        var continueButton = new Button
        {
            Content = "Launch Anyway",
            MinWidth = 120
        };
        continueButton.Classes.Add("action");
        continueButton.Click += (_, _) =>
        {
            decision = SportShieldDecision.Launch;
            dialog?.Close(true);
        };
        var trustButton = new Button
        {
            Content = "Trust This Title",
            MinWidth = 140,
            IsEnabled = false
        };
        trustButton.Classes.Add("action");
        promiseCheck.IsCheckedChanged += (_, _) => trustButton.IsEnabled = promiseCheck.IsChecked == true;
        trustButton.Click += (_, _) =>
        {
            decision = SportShieldDecision.TrustAndLaunch;
            dialog?.Close(true);
        };
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(continueButton);
        buttons.Children.Add(trustButton);
        root.Children.Add(buttons);

        dialog = new Window
        {
            Title = "SportShield Override",
            Width = ScaleDialogSize(520, _uiScale),
            Height = ScaleDialogSize(360, _uiScale),
            CanResize = false,
            Background = new SolidColorBrush(Color.Parse("#17130F")),
            Content = WrapDialogForUiScale(root, _uiScale),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        await dialog.ShowDialog(this);
        return decision;
    }

    private void TryUpdateNesRomInfoOnFailure(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        if (!IsNesRom(path))
            return;

        string? info = BuildNesRomInfo(path);
        if (info != null && RomInfoText != null)
            RomInfoText.Text = info;
    }

    private static string? BuildNesRomInfo(string path)
    {
        try
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length < 16)
                return $"NES: {Path.GetFileName(path)}";

            int prgBanks = data[4];
            int chrBanks = data[5];
            int mapper = (data[7] & 0xF0) | ((data[6] >> 4) & 0x0F);
            int prgSize = prgBanks * 16;
            int chrSize = chrBanks * 8;
            return $"NES: {Path.GetFileName(path)} | PRG {prgSize}KB | CHR {chrSize}KB | Mapper {mapper}";
        }
        catch
        {
            return null;
        }
    }

    private static void LogException(Exception ex, string context)
    {
        if (IsIgnorableBackgroundException(ex))
            return;

        Console.WriteLine($"[UI-ERROR] {context}: {ex.Message}");
        Console.WriteLine(ex.ToString());
        if (ex.InnerException != null)
        {
            Console.WriteLine($"[UI-ERROR] {context} inner: {ex.InnerException.Message}");
            Console.WriteLine(ex.InnerException.ToString());
        }
    }

    private static bool IsIgnorableBackgroundException(Exception ex)
    {
        if (ContainsDbusServiceUnknown(ex))
            return true;

        if (ex is AggregateException agg)
        {
            foreach (var inner in agg.Flatten().InnerExceptions)
            {
                if (ContainsDbusServiceUnknown(inner))
                    return true;
            }
        }

        return false;
    }

    private static bool ContainsDbusServiceUnknown(Exception ex)
    {
        return ex.ToString().IndexOf("org.freedesktop.DBus.Error.ServiceUnknown", StringComparison.OrdinalIgnoreCase) >= 0
            || ex.GetType().FullName?.IndexOf("Tmds.DBus.Protocol.DBusException", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private void AddRecentRom(string? path, bool save = true, bool updateCombo = true)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        string fullPath = path;
        _recentRomPaths.RemoveAll(p => string.Equals(p, fullPath, StringComparison.OrdinalIgnoreCase));
        _recentRomPaths.Insert(0, fullPath);
        if (_recentRomPaths.Count > 5)
            _recentRomPaths.RemoveRange(5, _recentRomPaths.Count - 5);

        if (save)
            SaveSettings();

        if (updateCombo)
        {
            Dispatcher.UIThread.Post(UpdateRecentRomCombo, DispatcherPriority.Background);
        }
    }

    private void UpdateRecentRomCombo()
    {
        if (RecentRomCombo == null)
            return;

        _recentRomUpdating = true;
        try
        {
            RecentRomCombo.Items.Clear();
            ComboBoxItem? selected = null;
            foreach (var path in _recentRomPaths)
            {
                string name = Path.GetFileName(path);
                var item = new ComboBoxItem { Content = FormatRecentRomLabel(path, name), Tag = path };
                ToolTip.SetTip(item, path);
                RecentRomCombo.Items.Add(item);
                if (!string.IsNullOrWhiteSpace(_romPath)
                    && string.Equals(path, _romPath, StringComparison.OrdinalIgnoreCase))
                {
                    selected = item;
                }
            }
            RecentRomCombo.SelectedItem = selected;
        }
        finally
        {
            _recentRomUpdating = false;
        }
    }

    private string FormatRecentRomLabel(string path, string fallbackName)
    {
        int stars = GetTitleStars(path);
        string starsText = new string('★', stars) + new string('☆', Math.Max(0, 6 - stars));
        string name = string.IsNullOrWhiteSpace(fallbackName) ? Path.GetFileName(path) : fallbackName;
        return $"{starsText}  {name}";
    }

    private int GetTitleStars(string? romPath)
    {
        if (string.IsNullOrWhiteSpace(romPath))
            return 0;

        string? key = GetTitleStatsKey(romPath);
        if (string.IsNullOrWhiteSpace(key) || !_titleStats.TryGetValue(key, out TitleStatsEntry? entry))
            return 0;

        double hours = entry.TotalPlaySeconds / 3600.0;
        int stars = 0;
        if (entry.LaunchCount >= 1 || entry.TotalPlaySeconds >= 5 * 60)
            stars = 1;
        if (entry.LaunchCount >= 3 || hours >= 0.5)
            stars = 2;
        if (entry.LaunchCount >= 5 || hours >= 2)
            stars = 3;
        if (entry.LaunchCount >= 10 || hours >= 6)
            stars = 4;
        if (entry.LaunchCount >= 20 || hours >= 15)
            stars = 5;
        if (entry.LaunchCount >= 40 || hours >= 40)
            stars = 6;
        return stars;
    }

    private RomPickerStats GetRomPickerStats(string romPath)
    {
        string? key = GetTitleStatsKey(romPath);
        if (string.IsNullOrWhiteSpace(key) || !_titleStats.TryGetValue(key, out TitleStatsEntry? entry))
            return new RomPickerStats(0, "Unplayed", 0, 0);

        double hours = entry.TotalPlaySeconds / 3600.0;
        string launchesText = entry.LaunchCount == 1 ? "1 start" : $"{entry.LaunchCount} starts";
        string hoursText = hours >= 1
            ? $"{hours:0.0}h"
            : $"{Math.Max(0, Math.Round(entry.TotalPlaySeconds / 60.0)):0} min";
        return new RomPickerStats(GetTitleStars(romPath), $"{launchesText} • {hoursText}", entry.LaunchCount, entry.TotalPlaySeconds);
    }

    private void OnRecentRomSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_recentRomUpdating || RecentRomCombo?.SelectedItem is not ComboBoxItem item)
            return;

        if (item.Tag is string path && !string.IsNullOrWhiteSpace(path))
        {
            _romPath = path;
            if (RomPathText != null)
                RomPathText.Text = _romPath;
            ApplyPsxSbiSelectionForRom(_romPath);
            StatusText.Text = "ROM selected (recent)";
            AddRecentRom(_romPath);
            RefreshAutoFireUi();
            if (Pgm2Adapter.IsSupportedArchive(_romPath) || KovPgmAdapter.IsSupportedArchive(_romPath))
            {
                StatusText.Text = "Starting recent arcade ROM";
                OnStart(null, null);
            }
        }
    }

    private async void OnAbout(object? sender, RoutedEventArgs e)
    {
        var zuulView = new Zuul.ZuulView
        {
            Width = 360,
            Height = 280,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        zuulView.LoadDefault();

        var credit = new TextBlock
        {
            Text = "Made by Nichlas and AI",
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 2)
        };

        var loadButton = new Button
        {
            Content = "Load JOX...",
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 8)
        };
        loadButton.Click += async (_, _) =>
        {
            if (StorageProvider == null)
                return;
            var options = new FilePickerOpenOptions
            {
                Title = "Load JOX Demon ROM",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("JOX Demon ROM")
                    {
                        Patterns = new[] { "*.jox" }
                    }
                }
            };
            var startFolder = await TryGetJoxAssetsFolderAsync();
            if (startFolder != null)
                options.SuggestedStartLocation = startFolder;
            var files = await StorageProvider.OpenFilePickerAsync(options);
            if (files.Count == 0)
                return;
            await using var stream = await files[0].OpenReadAsync();
            try
            {
                zuulView.LoadFromStream(stream);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ZuulView] load failed: {ex.Message}");
            }
        };

        var logoButton = new Button
        {
            Content = "Load EutherDrive Logo",
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 6)
        };
        logoButton.Click += (_, _) => zuulView.LoadEmbedded("eutherdrive_logo.jox");

        var layout = new StackPanel
        {
            Spacing = 4,
            Margin = new Thickness(12)
        };
        layout.Children.Add(zuulView);
        layout.Children.Add(credit);
        layout.Children.Add(logoButton);
        layout.Children.Add(loadButton);

        var dialog = new Window
        {
            Title = "About",
            Width = ScaleDialogSize(420, _uiScale),
            Height = ScaleDialogSize(420, _uiScale),
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = WrapDialogForUiScale(layout, _uiScale)
        };
        dialog.KeyDown += (_, args) => zuulView.InjectKeyDown(args.Key);
        dialog.KeyUp += (_, args) => zuulView.InjectKeyUp(args.Key);

        await dialog.ShowDialog(this);
    }

    private async Task<IStorageFolder?> TryGetJoxAssetsFolderAsync()
    {
        if (StorageProvider == null)
            return null;

        string? FindAssetsPath()
        {
            string baseDir = AppContext.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDir, "Assets"),
                Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "EutherDrive.UI", "Assets")),
                Path.Combine(Environment.CurrentDirectory, "EutherDrive.UI", "Assets"),
                Path.Combine(Environment.CurrentDirectory, "Assets")
            };

            foreach (string path in candidates)
            {
                if (File.Exists(Path.Combine(path, "zuul_demo.jox")))
                    return path;
                if (Directory.Exists(path))
                    return path;
            }

            return null;
        }

        string? assetsPath = FindAssetsPath();
        if (string.IsNullOrWhiteSpace(assetsPath))
            return null;
        return await StorageProvider.TryGetFolderFromPathAsync(assetsPath);
    }

    private void ApplyRegionOverrideToCore(bool resetIfRunning)
    {
        if (_core is MdTracerAdapter adapter)
        {
            adapter.SetRegionOverride(RegionOverride);
            UpdateEmuTargetFps();
            if (resetIfRunning && !string.IsNullOrWhiteSpace(_romPath))
            {
                adapter.Reset();
                StatusText.Text = $"Region override set to {RegionOverride}. Reset applied.";
            }
            return;
        }

        if (_core is SnesAdapter snes)
        {
            snes.SetRegionOverride(RegionOverride);
            UpdateEmuTargetFps();
            if (resetIfRunning && !string.IsNullOrWhiteSpace(_romPath))
            {
                snes.Reset();
                StatusText.Text = $"Region override set to {RegionOverride}. Reset applied.";
            }
            else if (resetIfRunning)
            {
                StatusText.Text = $"Region override set to {RegionOverride}.";
            }
            return;
        }

        if (_core is EutherDrive.Core.Sega32XAdapter s32x)
        {
            s32x.SetRegionOverride(RegionOverride);
            UpdateEmuTargetFps();
            if (resetIfRunning && !string.IsNullOrWhiteSpace(_romPath))
            {
                s32x.Reset();
                StatusText.Text = $"Region override set to {RegionOverride}. Reset applied.";
            }
            else if (resetIfRunning)
            {
                StatusText.Text = $"Region override set to {RegionOverride}.";
            }
            return;
        }
    }

    private void ApplyFrameRateModeToCore(bool resetIfRunning)
    {
        if (_core is MdTracerAdapter adapter)
        {
            adapter.SetFrameRateMode(_frameRateMode);
            UpdateEmuTargetFps();
            if (resetIfRunning && !string.IsNullOrWhiteSpace(_romPath))
            {
                adapter.Reset();
                StatusText.Text = $"Frame rate set to {_frameRateMode}. Reset applied.";
            }
            return;
        }

        if (_core is SmsGgAdapter sms)
        {
            sms.SetFrameRateMode(_frameRateMode);
            UpdateEmuTargetFps();
            if (resetIfRunning && !string.IsNullOrWhiteSpace(_romPath))
            {
                sms.Reset();
                StatusText.Text = $"Frame rate set to {_frameRateMode}. Reset applied.";
            }
            return;
        }

        if (_core is PsxAdapter psx)
        {
            psx.SetFrameRateMode(_frameRateMode);
            UpdateEmuTargetFps();
        }
    }

    private void OnPsxVideoStandardChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_psxVideoStandardUpdating)
            return;
        if (PsxVideoStandardCombo?.SelectedItem is not ComboBoxItem item)
            return;

        _psxVideoStandardMode = item.Tag?.ToString() switch
        {
            "PAL" => PsxVideoStandardMode.PAL,
            "NTSC" => PsxVideoStandardMode.NTSC,
            _ => PsxVideoStandardMode.Auto
        };

        PsxAdapter.VideoStandardMode = _psxVideoStandardMode;
        if (_core is PsxAdapter psx)
        {
            psx.SetVideoStandardMode(_psxVideoStandardMode);
            UpdateEmuTargetFps();
        }

        UpdatePsxVideoStandardCombo();
        SaveSettings();
    }

    private void ApplyDefaultCpuCyclesPerLine()
    {
        if (_core is not MdTracerAdapter adapter)
            return;
        adapter.SetCpuCyclesPerLine(DefaultCpuCyclesPerLine);
        if (CpuCyclesTextBox != null)
            CpuCyclesTextBox.Text = DefaultCpuCyclesPerLine.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private void SetStatus(string message)
    {
        StatusText.Text = message;
    }

    private bool PauseEmulation()
    {
        bool wasRunning = _emuRunning;
        if (wasRunning)
        {
            _timer.Stop();
            StopEmuLoop();
        }
        return wasRunning;
    }

    private void ResumeEmulation(bool wasRunning)
    {
        if (!wasRunning)
            return;
        StartEmuLoop();
        _timer.Start();
    }

    private void ApplyMasterVolumeToCore()
    {
        int effectiveVolumePercent = GetEffectiveMasterVolumePercent();
        _ambientMusicController.SetMasterVolumePercent(effectiveVolumePercent);
        if (_core is MdTracerAdapter adapter)
            adapter.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is SmsGgAdapter sms)
            sms.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is SnesAdapter snes)
            snes.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is PceCdAdapter pce)
            pce.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is GbaAdapter gba)
            gba.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is GbAdapter gb)
            gb.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is NesAdapter nes)
            nes.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is PsxAdapter psx)
            psx.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is N64Adapter n64)
            n64.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is McsArcadeAdapter mcs)
            mcs.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is Pgm2Adapter pgm2)
            pgm2.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is KovPgmAdapter kov)
            kov.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is NeoGeoAdapter neoGeo)
            neoGeo.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is OutZoneAdapter outZone)
            outZone.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is BatsugunAdapter batsugun)
            batsugun.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is EutherDrive.Core.Arcade.Technos.XainSleenaAdapter xain)
            xain.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is Deco32Adapter deco32)
            deco32.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is BoogwingAdapter boogwing)
            boogwing.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is EutherDrive.Core.Arcade.Konami.TmntAdapter tmnt)
            tmnt.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is EutherDrive.Core.Arcade.Cps1.Cps1DinoAdapter cps1)
            cps1.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is EutherDrive.Core.Arcade.Cps2.Cps2DdsomAdapter cps2)
            cps2.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is EutherDrive.Core.Arcade.Taito.TaitoF2ThunderFoxAdapter thundfox)
            thundfox.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is DariusGaidenAdapter dariusg)
            dariusg.SetMasterVolumePercent(effectiveVolumePercent);
        else if (_core is ArkanoidAdapter arkanoid)
            arkanoid.SetMasterVolumePercent(effectiveVolumePercent);
    }

    private int GetEffectiveMasterVolumePercent()
        => Math.Clamp(_masterVolumeX2Override ? _masterVolumePercent * 2 : _masterVolumePercent, 0, 200);

    private void ApplyAudioMixToCore()
    {
        if (_core is MdTracerAdapter adapter)
        {
            adapter.SetPsgMixPercent(_psgMixPercent);
            adapter.SetYmMixPercent(_ymMixPercent);
            adapter.SetPsgNoiseMixPercent(_noiseMixPercent);
        }
        else if (_core is SmsGgAdapter sms)
        {
            sms.SetPsgMixPercent(_psgMixPercent);
            sms.SetYmMixPercent(_ymMixPercent);
            sms.SetPsgNoiseMixPercent(_noiseMixPercent);
        }
        else if (_core is NeoGeoAdapter neoGeo)
        {
            neoGeo.SetPsgMixPercent(_psgMixPercent);
            neoGeo.SetYmMixPercent(_ymMixPercent);
        }
    }

    private void UpdateMasterVolumeText()
    {
        if (MasterVolumeValueText != null)
            MasterVolumeValueText.Text = $"{_masterVolumePercent}%";
        if (MasterVolumeX2OverrideCheck != null)
            ToolTip.SetTip(MasterVolumeX2OverrideCheck, $"Effective master volume: {GetEffectiveMasterVolumePercent()}%");
    }

    private void UpdateMachineRoomMusicVolumeText()
    {
        if (MachineRoomMusicVolumeText != null)
            MachineRoomMusicVolumeText.Text = $"{_machineRoomMusicVolumePercent}%";
    }

    private async Task RefreshMachineRoomSeekAsync()
    {
        await _machineRoomMiniPlayerController.RefreshPositionAsync();
        UpdateMachineRoomSeekUi(_machineRoomMiniPlayerController.GetSnapshot());
    }

    private void UpdateMachineRoomSeekUi(MachineRoomMiniPlayerSnapshot miniPlayer)
    {
        if (MachineRoomSeekSlider == null)
            return;

        bool canSeek = miniPlayer.HasSelection && miniPlayer.CanSeek && miniPlayer.DurationSeconds > 0;
        MachineRoomSeekSlider.IsVisible = canSeek;
        MachineRoomSeekSlider.IsEnabled = canSeek;
        if (!canSeek || _machineRoomSeekCommitTimer.IsEnabled)
            return;

        double duration = Math.Max(1, miniPlayer.DurationSeconds);
        double position = Math.Clamp(miniPlayer.PositionSeconds, 0, duration);
        _updatingMachineRoomSeekUi = true;
        try
        {
            MachineRoomSeekSlider.Maximum = duration;
            MachineRoomSeekSlider.Value = position;
        }
        finally
        {
            _updatingMachineRoomSeekUi = false;
        }
    }

    private void UpdateMachineRoomMp3FolderUi()
    {
        if (MachineRoomMp3FolderButton == null)
            return;

        MachineRoomMp3FolderButton.Content = "Media Dir";
        ToolTip.SetTip(
            MachineRoomMp3FolderButton,
            string.IsNullOrWhiteSpace(_machineRoomMp3FolderPath)
                ? "Set media random folder"
                : $"Media random folder: {_machineRoomMp3FolderPath}");
    }

    private static string GetAmbientMusicCachePath()
        => Path.Combine(Directory.GetCurrentDirectory(), AmbientMusicCacheDirectoryName);

    private static string GetMachineRoomCoverCachePath()
        => Path.Combine(Directory.GetCurrentDirectory(), MachineRoomCoverCacheDirectoryName);

    private void OnAmbientMusicStateChanged(object? sender, EventArgs e)
    {
        AmbientMusicSnapshot snapshot = _ambientMusicController.GetSnapshot();
        MachineRoomMiniPlayerSnapshot miniPlayer = _machineRoomMiniPlayerController.GetSnapshot();
        Dispatcher.UIThread.Post(() => UpdateMachineRoomUi(snapshot, miniPlayer), DispatcherPriority.Background);
    }

    private void OnMachineRoomMiniPlayerStateChanged(object? sender, EventArgs e)
    {
        AmbientMusicSnapshot ambient = _ambientMusicController.GetSnapshot();
        MachineRoomMiniPlayerSnapshot miniPlayer = _machineRoomMiniPlayerController.GetSnapshot();
        Dispatcher.UIThread.Post(() => UpdateMachineRoomUi(ambient, miniPlayer), DispatcherPriority.Background);
    }

    private void UpdateAmbientMusicUi(AmbientMusicSnapshot snapshot)
        => UpdateMachineRoomUi(snapshot, _machineRoomMiniPlayerController.GetSnapshot());

    private void UpdateMachineRoomUi(AmbientMusicSnapshot ambient, MachineRoomMiniPlayerSnapshot miniPlayer)
    {
        bool showMiniPlayer = !ambient.IsActive && (miniPlayer.HasSelection || miniPlayer.IsPlaying);

        if (AmbientMusicTitleText != null)
            AmbientMusicTitleText.Text = showMiniPlayer ? miniPlayer.TrackTitle : ambient.TrackTitle;
        if (AmbientMusicStatusText != null)
            AmbientMusicStatusText.Text = showMiniPlayer ? miniPlayer.StatusText : ambient.StatusText;
        if (MachineRoomPreviousButton != null)
            MachineRoomPreviousButton.IsEnabled = miniPlayer.HasSelection;
        if (MachineRoomPlayPauseButton != null)
        {
            MachineRoomPlayPauseButton.IsEnabled = miniPlayer.HasSelection;
            MachineRoomPlayPauseButton.Content = miniPlayer.IsPlaying && !miniPlayer.IsPaused ? "Pause" : "Play";
        }
        if (MachineRoomNextButton != null)
            MachineRoomNextButton.IsEnabled = miniPlayer.HasSelection;
        if (MachineRoomRandomButton != null)
            MachineRoomRandomButton.IsEnabled = !string.IsNullOrWhiteSpace(_machineRoomMp3FolderPath);
        if (MachineRoomStopButton != null)
            MachineRoomStopButton.IsEnabled = miniPlayer.HasSelection || miniPlayer.IsPlaying;
        if (AmbientMusicButton != null)
            AmbientMusicButton.IsEnabled = !ambient.IsBusy;
        UpdateAmbientMusicCover(showMiniPlayer ? miniPlayer.CoverPath : ambient.CoverPath);
        UpdateMachineRoomSeekUi(showMiniPlayer ? miniPlayer : default);
        UpdateMachineRoomVideoPlacement(showMiniPlayer ? miniPlayer : default);
        MaybeUpdateDeckMonitorUi(force: true);
    }

    private void UpdateMachineRoomVideoPlacement(MachineRoomMiniPlayerSnapshot miniPlayer)
    {
        bool showVideo = miniPlayer.HasSelection && miniPlayer.IsVideo;
        if (!showVideo)
        {
            _machineRoomMediaOnMainScreen = false;
            _machineRoomHasVideoFrame = false;
        }

        if (MachineRoomMiniMediaFrameHost != null)
            MachineRoomMiniMediaFrameHost.IsVisible = showVideo && !_machineRoomMediaOnMainScreen && _machineRoomHasVideoFrame;
        if (MachineRoomBigMediaFrameHost != null)
            MachineRoomBigMediaFrameHost.IsVisible = showVideo && _machineRoomMediaOnMainScreen && _machineRoomHasVideoFrame;
        if (AmbientMusicCoverImage != null)
            AmbientMusicCoverImage.IsVisible = !showVideo || !_machineRoomMediaOnMainScreen;
        if (MachineRoomMiniEmulatorHost != null)
            MachineRoomMiniEmulatorHost.IsVisible = showVideo && _machineRoomMediaOnMainScreen;
        if (ScreenContentRoot != null)
            ScreenContentRoot.IsVisible = !(showVideo && _machineRoomMediaOnMainScreen);
        if (NativeScreenOverlayHost != null)
            NativeScreenOverlayHost.IsVisible = !(showVideo && _machineRoomMediaOnMainScreen);
        if (MachineRoomMediaSwapButton != null)
        {
            MachineRoomMediaSwapButton.IsEnabled = showVideo;
            MachineRoomMediaSwapButton.Content = _machineRoomMediaOnMainScreen ? "Dock" : "Swap";
            ToolTip.SetTip(
                MachineRoomMediaSwapButton,
                _machineRoomMediaOnMainScreen
                    ? "Move Machine Room video back to the small screen"
                    : "Move Machine Room video to the main screen");
        }

        PresentLastMachineRoomVideoFrame();
    }

    private void PresentMachineRoomMiniEmulatorFrame(
        ReadOnlySpan<byte> source,
        int width,
        int height,
        int stride,
        in FrameBlitOptions options)
    {
        if (!_machineRoomMediaOnMainScreen
            || source.IsEmpty
            || width <= 0
            || height <= 0
            || stride <= 0
            || MachineRoomMiniEmulatorHost == null)
        {
            return;
        }

        if (_machineRoomMiniEmulatorSurface == null)
        {
            _machineRoomMiniEmulatorSurface = new WriteableBitmapRenderSurface();
            MachineRoomMiniEmulatorHost.Children.Clear();
            MachineRoomMiniEmulatorHost.Children.Add(_machineRoomMiniEmulatorSurface.View);
        }

        _machineRoomMiniEmulatorSurface.Present(source, width, height, stride, options, measurePerf: false);
        _machineRoomMiniEmulatorSurface.View.InvalidateVisual();
    }

    private void OnMachineRoomVideoFrameReady(object? sender, MachineRoomVideoFrameEventArgs e)
    {
        byte[] pixels = e.Pixels;
        int width = e.Width;
        int height = e.Height;
        int stride = e.Stride;
        Dispatcher.UIThread.Post(() => PresentMachineRoomVideoFrame(pixels, width, height, stride));
    }

    private void PresentMachineRoomVideoFrame(byte[] pixels, int width, int height, int stride)
    {
        if (pixels.Length == 0 || width <= 0 || height <= 0 || stride <= 0)
            return;

        _machineRoomHasVideoFrame = true;
        _machineRoomLastVideoFrame = pixels;
        _machineRoomLastVideoWidth = width;
        _machineRoomLastVideoHeight = height;
        _machineRoomLastVideoStride = stride;
        _machineRoomLastVideoOptions = new FrameBlitOptions(SharpPixels: false, ForceOpaque: true);

        MachineRoomMiniPlayerSnapshot miniPlayer = _machineRoomMiniPlayerController.GetSnapshot();
        bool showVideo = miniPlayer.HasSelection && miniPlayer.IsVideo;
        if (!showVideo)
            return;

        if (MachineRoomMiniMediaFrameHost != null)
            MachineRoomMiniMediaFrameHost.IsVisible = !_machineRoomMediaOnMainScreen;
        if (MachineRoomBigMediaFrameHost != null)
            MachineRoomBigMediaFrameHost.IsVisible = _machineRoomMediaOnMainScreen;

        if (_machineRoomMediaOnMainScreen)
            PresentMachineRoomVideoFrameInHost(MachineRoomBigMediaFrameHost, ref _machineRoomBigMediaSurface, pixels, width, height, stride, _machineRoomLastVideoOptions);
        else
            PresentMachineRoomVideoFrameInHost(MachineRoomMiniMediaFrameHost, ref _machineRoomMiniMediaSurface, pixels, width, height, stride, _machineRoomLastVideoOptions);
    }

    private void PresentLastMachineRoomVideoFrame()
    {
        if (!_machineRoomHasVideoFrame
            || _machineRoomLastVideoFrame == null
            || _machineRoomLastVideoWidth <= 0
            || _machineRoomLastVideoHeight <= 0
            || _machineRoomLastVideoStride <= 0)
        {
            return;
        }

        if (_machineRoomMediaOnMainScreen)
            PresentMachineRoomVideoFrameInHost(MachineRoomBigMediaFrameHost, ref _machineRoomBigMediaSurface, _machineRoomLastVideoFrame, _machineRoomLastVideoWidth, _machineRoomLastVideoHeight, _machineRoomLastVideoStride, _machineRoomLastVideoOptions);
        else
            PresentMachineRoomVideoFrameInHost(MachineRoomMiniMediaFrameHost, ref _machineRoomMiniMediaSurface, _machineRoomLastVideoFrame, _machineRoomLastVideoWidth, _machineRoomLastVideoHeight, _machineRoomLastVideoStride, _machineRoomLastVideoOptions);
    }

    private static void PresentMachineRoomVideoFrameInHost(
        Panel? host,
        ref WriteableBitmapRenderSurface? surface,
        ReadOnlySpan<byte> pixels,
        int width,
        int height,
        int stride,
        in FrameBlitOptions options)
    {
        if (host == null)
            return;

        if (surface == null)
        {
            surface = new WriteableBitmapRenderSurface();
            host.Children.Clear();
            host.Children.Add(surface.View);
        }

        surface.Present(pixels, width, height, stride, options, measurePerf: false);
        surface.View.InvalidateVisual();
    }

    private void UpdateAmbientMusicCover(string? coverPath)
    {
        DisposeAmbientMusicCoverBitmap();

        if (AmbientMusicCoverImage == null || string.IsNullOrWhiteSpace(coverPath) || !File.Exists(coverPath))
        {
            if (AmbientMusicCoverImage != null)
                AmbientMusicCoverImage.Source = null;
            return;
        }

        try
        {
            _ambientMusicCoverBitmap = new Bitmap(coverPath);
            AmbientMusicCoverImage.Source = _ambientMusicCoverBitmap;
        }
        catch
        {
            AmbientMusicCoverImage.Source = null;
            _ambientMusicCoverBitmap = null;
        }
    }

    private void DisposeAmbientMusicCoverBitmap()
    {
        if (_ambientMusicCoverBitmap == null)
            return;

        if (AmbientMusicCoverImage != null)
            AmbientMusicCoverImage.Source = null;
        _ambientMusicCoverBitmap.Dispose();
        _ambientMusicCoverBitmap = null;
    }

    private void OnMasterVolumeChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        int percent = (int)Math.Round(e.NewValue);
        if (percent < 0) percent = 0;
        else if (percent > 100) percent = 100;
        if (percent == _masterVolumePercent)
            return;

        _masterVolumePercent = percent;
        UpdateMasterVolumeText();
        ApplyMasterVolumeToCore();
        MaybeUpdateDeckMonitorUi(force: true);
        SaveSettings();
    }

    private void OnMasterVolumeX2OverrideChanged(object? sender, RoutedEventArgs e)
    {
        bool enabled = MasterVolumeX2OverrideCheck?.IsChecked == true;
        if (enabled == _masterVolumeX2Override)
            return;

        _masterVolumeX2Override = enabled;
        UpdateMasterVolumeText();
        ApplyMasterVolumeToCore();
        MaybeUpdateDeckMonitorUi(force: true);
        SaveSettings();
    }

    private void OnMachineRoomMusicVolumeChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        int percent = ClampPercent((int)Math.Round(e.NewValue));
        if (percent == _machineRoomMusicVolumePercent)
            return;

        _machineRoomMusicVolumePercent = percent;
        _machineRoomMiniPlayerController.SetVolumePercent(_machineRoomMusicVolumePercent);
        UpdateMachineRoomMusicVolumeText();
        SaveSettings();
    }

    private void OnMachineRoomSeekChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingMachineRoomSeekUi)
            return;

        MachineRoomMiniPlayerSnapshot miniPlayer = _machineRoomMiniPlayerController.GetSnapshot();
        if (!miniPlayer.CanSeek || miniPlayer.DurationSeconds <= 0)
            return;

        _pendingMachineRoomSeekSeconds = Math.Clamp(e.NewValue, 0, miniPlayer.DurationSeconds);
        _machineRoomSeekCommitTimer.Stop();
        _machineRoomSeekCommitTimer.Start();
    }

    private void MaybeUpdateDeckMonitorUi(bool force = false)
    {
        if (DeckMonitorPulseText == null)
            return;

        long nowMs = _deckMonitorSessionStopwatch.ElapsedMilliseconds;
        if (!force && nowMs - _deckMonitorLastRefreshMs < 250)
            return;

        _deckMonitorLastRefreshMs = nowMs;
        UpdateDeckMonitorUi();
    }

    private void UpdateDeckMonitorUi()
    {
        AmbientMusicSnapshot ambient = _ambientMusicController.GetSnapshot();
        bool romRunning = _emuRunning && _core != null;
        bool audioEnabled = AudioEnabledCheck?.IsChecked == true || AudioEnvEnabled;

        if (DeckMonitorPulseText != null)
            DeckMonitorPulseText.Text = GetDeckMonitorPulseText(romRunning, audioEnabled, ambient);
        if (DeckMonitorSystemText != null)
            DeckMonitorSystemText.Text = GetDeckMonitorSystemText();
        if (DeckMonitorQueueText != null)
            DeckMonitorQueueText.Text = GetDeckMonitorQueueText();
        if (DeckMonitorVideoText != null)
            DeckMonitorVideoText.Text = GetDeckMonitorVideoText(romRunning);
        if (DeckMonitorMixText != null)
            DeckMonitorMixText.Text = GetDeckMonitorMixText(romRunning, audioEnabled, ambient);
        if (DeckMonitorHeadroomText != null)
            DeckMonitorHeadroomText.Text = GetDeckMonitorHeadroomText(romRunning);
        if (DeckMonitorUptimeText != null)
            DeckMonitorUptimeText.Text = FormatDeckMonitorUptime(_deckMonitorSessionStopwatch.Elapsed);
        if (DeckMonitorHintText != null)
            DeckMonitorHintText.Text = GetDeckMonitorHintText(romRunning, audioEnabled, ambient);
    }

    private string GetDeckMonitorPulseText(bool romRunning, bool audioEnabled, AmbientMusicSnapshot ambient)
    {
        int effectiveVolumePercent = GetEffectiveMasterVolumePercent();
        string romText = romRunning
            ? "ROM LIVE"
            : string.IsNullOrWhiteSpace(_romPath)
                ? "ROM EMPTY"
                : "ROM ARMED";
        string audioText = !audioEnabled
            ? "AUDIO OFF"
            : effectiveVolumePercent == 0
                ? "AUDIO 0%"
                : "AUDIO ON";
        string ambientText = ambient.IsBusy
            ? "AMBIENT LOAD"
            : ambient.IsActive
                ? romRunning
                    ? "AMBIENT HOLD"
                    : audioEnabled && effectiveVolumePercent > 0
                        ? "AMBIENT LIVE"
                        : "AMBIENT ARMED"
                : "AMBIENT OFF";
        return $"{romText} | {audioText} | {ambientText}";
    }

    private string GetDeckMonitorSystemText()
    {
        if (_core == null)
            return UseDummyCoreCheck?.IsChecked == true ? "DummyCore queued" : "Standby";

        return _core switch
        {
            DummyCore => "Diagnostic DummyCore",
            SnesAdapter => "Super Nintendo",
            NesAdapter => "Nintendo Entertainment System",
            SmsGgAdapter => "Master System / Game Gear",
            GbAdapter => "Game Boy / Color",
            GbaAdapter => "Game Boy Advance",
            PsxAdapter => "PlayStation",
            Ps2Adapter => "PlayStation 2 (EutherEmotion)",
            PceCdAdapter => "PC Engine CD",
            EutherDrive.Core.SegaCd.SegaCdAdapter => "Mega-CD / Sega CD",
            EutherDrive.Core.Sega32XAdapter => "Sega 32X",
            N64Adapter => "Nintendo 64",
            Deco32Adapter => "Data East Deco32",
            BoogwingAdapter => "Data East Boogie Wings",
            EutherDrive.Core.Arcade.DataEast.Hshavoc.HshavocAdapter => "Data East HSHavoc",
            NeoGeoAdapter => "Neo Geo",
            OutZoneAdapter => "Toaplan Out Zone",
            Pgm2Adapter => "IGS PGM2",
            KovPgmAdapter => "IGS PGM",
            TaitoF2ThunderFoxAdapter => "Taito F2",
            ArkanoidAdapter => "Taito Arkanoid",
            EutherDrive.Core.Arcade.Cps2.Cps2DdsomAdapter => "Arcade CPS2",
            MdTracerAdapter => "Mega Drive / Genesis",
            _ => _core.GetType().Name
        };
    }

    private string GetDeckMonitorQueueText()
    {
        if (string.IsNullOrWhiteSpace(_romPath))
            return UseDummyCoreCheck?.IsChecked == true ? "DummyCore run path" : "No cartridge armed";

        return Path.GetFileName(_romPath);
    }

    private string GetDeckMonitorVideoText(bool romRunning)
    {
        string backend = _renderBackendMode switch
        {
            RenderBackendMode.OpenGl => "OpenGL",
            RenderBackendMode.Vulkan => RenderBackendConfig.StartupMode == RenderBackendMode.Vulkan
                ? "Vulkan"
                : "Vulkan (restart)",
            _ => "Bitmap"
        };

        string resolution = _lastPresentedWidth > 0 && _lastPresentedHeight > 0
            ? $"{_lastPresentedWidth}x{_lastPresentedHeight}"
            : romRunning
                ? "syncing"
                : "idle";

        if (!romRunning)
        {
            _n64MeterCore = null;
            return $"{backend} / {resolution}";
        }

        if (_core is N64Adapter n64)
        {
#if N64_LIVE_GPU
            backend += n64.UsesGpuRendering ? " / N64 GPU" : " / N64 software";
#endif
            long now = Stopwatch.GetTimestamp();
            long tasks = n64.GraphicsTaskCounter;
            int generation = n64.StatisticsGeneration;
            if (!ReferenceEquals(_n64MeterCore, n64) || generation != _n64MeterGeneration || tasks < _n64MeterTasks)
            {
                _n64MeterCore = n64;
                _n64MeterGeneration = generation;
                _n64MeterTasks = tasks;
                _n64MeterTicks = now;
                _n64GraphicsTasksPerSecond = 0;
            }
            else if (now - _n64MeterTicks >= Stopwatch.Frequency)
            {
                _n64GraphicsTasksPerSecond = (tasks - _n64MeterTasks) * (double)Stopwatch.Frequency / (now - _n64MeterTicks);
                _n64MeterTasks = tasks;
                _n64MeterTicks = now;
            }
            // RSP graphics tasks measure real work, not repeated UI polling.
            // They are intentionally labeled gfx/s, not unique displayed FPS.
            return $"{backend} / {resolution} / {_n64GraphicsTasksPerSecond:0.0} gfx/s";
        }

        double emuFps = Volatile.Read(ref _emuActualFps);
        if (emuFps > 0.1)
            return $"{backend} / {resolution} / {emuFps:0.0} fps";

        double targetFps = GetLiveTargetFps();
        return targetFps > 0.1
            ? $"{backend} / {resolution} / target {targetFps:0.0} fps"
            : $"{backend} / {resolution}";
    }

    private string GetDeckMonitorMixText(bool romRunning, bool audioEnabled, AmbientMusicSnapshot ambient)
    {
        int effectiveVolumePercent = GetEffectiveMasterVolumePercent();
        string audioText = !audioEnabled
            ? "audio disabled"
            : effectiveVolumePercent == 0
                ? "audio gated"
                : _core is EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter gauntlet && !gauntlet.HasAudioSignal
                    ? "audio silent (DCS pending)"
                : "audio live";
        string ambientText = ambient.IsBusy
            ? "ambient loading"
            : ambient.IsActive
                ? audioEnabled && effectiveVolumePercent > 0
                    ? "ambient playing"
                    : "ambient armed"
                : "ambient off";
        string volumeText = _masterVolumeX2Override
            ? $"Master {_masterVolumePercent}% x2 ({effectiveVolumePercent}%)"
            : $"Master {_masterVolumePercent}%";
        return $"{volumeText} / {audioText} / {ambientText}";
    }

    private string GetDeckMonitorHeadroomText(bool romRunning)
    {
        if (!romRunning)
            return "idle";

        if (_core is N64Adapter)
            return $"UI polling {Volatile.Read(ref _emuActualFps):0.0}/s; not game fps";

        if (_core is EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter gauntlet)
            return GetDeckMonitorGauntletStatus(gauntlet);

        double targetFps = GetLiveTargetFps();
        double capacityFps = Volatile.Read(ref _emuCapacityFps);
        if (!double.IsFinite(targetFps) || targetFps <= 0.1)
            return "measuring";
        if (!double.IsFinite(capacityFps) || capacityFps <= 0.1)
            return $"target {targetFps:0.0} fps / measuring";

        double spareFps = capacityFps - targetFps;
        double percent = (capacityFps / targetFps) * 100.0;
        string sign = spareFps >= 0 ? "+" : "";
        return $"cap {capacityFps:0.0} fps / {sign}{spareFps:0.0} ({percent:0}%)";
    }

    private string GetDeckMonitorGauntletStatus(EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter gauntlet)
    {
        double targetFps = GetLiveTargetFps();
        double capacityFps = Volatile.Read(ref _emuCapacityFps);
        string perf = double.IsFinite(targetFps) && targetFps > 0.1 && double.IsFinite(capacityFps) && capacityFps > 0.1
            ? $"cap {capacityFps:0.0}/{targetFps:0.0} fps"
            : "measuring";
        return $"{perf} / {gauntlet.DebugStatus}";
    }

    private string GetDeckMonitorHintText(bool romRunning, bool audioEnabled, AmbientMusicSnapshot ambient)
    {
        if (ambient.IsBusy)
            return "Crawler is scavenging StockTune for a fresh five-track night shift.";

        if (romRunning)
        {
            if (!audioEnabled || _masterVolumePercent == 0)
                return "Silent run. The deck is hot, but the global audio gate is closed.";

            return ambient.IsActive
                ? "Game audio and ambient are both live in the machine room."
                : "Signal locked. The deck is all game right now.";
        }

        if (ambient.IsActive)
        {
            if (!audioEnabled)
                return "Ambient is armed, but Enable audio is off.";
            if (_masterVolumePercent == 0)
                return "Ambient is armed, but master volume is pinned at 0%.";
            if (!string.IsNullOrWhiteSpace(ambient.TrackTitle)
                && !string.Equals(ambient.TrackTitle, "Cyberpunk Ambient", StringComparison.Ordinal))
            {
                return $"{ambient.TrackTitle} owns the room until you slot a ROM.";
            }

            return "Machine room lounge is live.";
        }

        if (!string.IsNullOrWhiteSpace(_romPath))
            return "Deck is armed. Hit Start and the machine room will hand over to the ROM.";

        return "Idle deck. Hit Music for a fresh crawl or arm a cartridge for launch.";
    }

    private static string FormatDeckMonitorUptime(TimeSpan elapsed)
    {
        if (elapsed.TotalHours >= 1)
            return $"{(int)elapsed.TotalHours}h {elapsed.Minutes:00}m";
        if (elapsed.TotalMinutes >= 1)
            return $"{(int)elapsed.TotalMinutes:00}m {elapsed.Seconds:00}s";
        return $"{Math.Max(0, elapsed.Seconds):00}s";
    }

    private void UpdatePsgMixText()
    {
        if (PsgMixValueText != null)
            PsgMixValueText.Text = $"{_psgMixPercent}%";
    }

    private void UpdateYmMixText()
    {
        if (YmMixValueText != null)
            YmMixValueText.Text = $"{_ymMixPercent}%";
    }

    private void UpdateNoiseMixText()
    {
        if (NoiseMixValueText != null)
            NoiseMixValueText.Text = $"{_noiseMixPercent}%";
    }

    private void OnPsgMixChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        int percent = ClampMixPercent((int)Math.Round(e.NewValue));
        if (percent == _psgMixPercent)
            return;
        _psgMixPercent = percent;
        UpdatePsgMixText();
        ApplyAudioMixToCore();
        SaveSettings();
    }

    private void OnYmMixChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        int percent = ClampMixPercent((int)Math.Round(e.NewValue));
        if (percent == _ymMixPercent)
            return;
        _ymMixPercent = percent;
        UpdateYmMixText();
        ApplyAudioMixToCore();
        SaveSettings();
    }

    private void OnNoiseMixChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        int percent = ClampMixPercent((int)Math.Round(e.NewValue));
        if (percent == _noiseMixPercent)
            return;
        _noiseMixPercent = percent;
        UpdateNoiseMixText();
        ApplyAudioMixToCore();
        SaveSettings();
    }

    private static int ClampMixPercent(int value)
    {
        if (value < 0) return 0;
        if (value > 200) return 200;
        return value;
    }

    private void SetRegionOverride(ConsoleRegion region, bool resetIfRunning, bool persist)
    {
        RegionOverride = region;
        UpdateRegionOverrideCombo();

        if (persist)
        {
            if (!string.IsNullOrWhiteSpace(_romRegionKey))
            {
                if (region == ConsoleRegion.Auto)
                    _romRegionOverrides.Remove(_romRegionKey);
                else
                    _romRegionOverrides[_romRegionKey] = region;
            }
            else
            {
                _defaultRegionOverride = region;
            }

            SaveSettings();
        }

        ApplyRegionOverrideToCore(resetIfRunning);
    }

    private void UpdateRomRegionHint(ConsoleRegion? hint)
    {
        RomRegionHint = hint ?? ConsoleRegion.Auto;
        UpdateRomRegionHintText();
        UpdateEmuTargetFps();
    }

    private void UpdateRomInfo(RomInfo info)
    {
        if (RomInfoText != null)
            RomInfoText.Text = string.IsNullOrWhiteSpace(info.ExtraInfo)
                ? info.Summary
                : $"{info.Summary}\n{info.ExtraInfo}";

        UpdateRomRegionHint(info.RegionHint);
        _romRegionKey = GetRomRegionKey(info);

        ConsoleRegion target = _defaultRegionOverride;
        if (!string.IsNullOrWhiteSpace(_romRegionKey) &&
            _romRegionOverrides.TryGetValue(_romRegionKey, out var perRom))
        {
            target = perRom;
        }

        SetRegionOverride(target, resetIfRunning: false, persist: false);

        _romSegaCdKey = null;
        _segaCdRamCartEnabled = false;
        _segaCdLoadCdToRam = false;
        _segaCdForceNoDisc = false;
        UpdateSegaCdOptionsUi();
    }

    private void UpdateSnesRomInfo(SnesAdapter adapter)
    {
        adapter.SetRegionOverride(RegionOverride);
        if (RomInfoText != null)
            RomInfoText.Text = adapter.RomSummary ?? "SNES ROM loaded.";
        UpdateRomRegionHint(adapter.RomRegionHint);
        _romRegionKey = null;
        _romSegaCdKey = null;
        _segaCdRamCartEnabled = false;
        _segaCdLoadCdToRam = false;
        _segaCdForceNoDisc = false;
        UpdateSegaCdOptionsUi();
    }

    private void UpdateNesRomInfo(NesAdapter adapter)
    {
        if (RomInfoText != null)
            RomInfoText.Text = adapter.RomSummary ?? "NES ROM loaded.";
        UpdateRomRegionHint(ConsoleRegion.Auto);
        _romRegionKey = null;
        _romSegaCdKey = null;
        _segaCdRamCartEnabled = false;
        _segaCdLoadCdToRam = false;
        _segaCdForceNoDisc = false;
        UpdateSegaCdOptionsUi();
    }

    private void UpdateGbaRomInfo(string romPath, GbaAdapter adapter)
    {
        string name = Path.GetFileName(romPath);
        if (RomInfoText != null)
            RomInfoText.Text = adapter.RomSummary ?? $"GBA: {name}";
        UpdateRomRegionHint(ConsoleRegion.Auto);
        _romRegionKey = null;
        _romSegaCdKey = null;
        _segaCdRamCartEnabled = false;
        _segaCdLoadCdToRam = false;
        _segaCdForceNoDisc = false;
        UpdateSegaCdOptionsUi();
    }

    private void UpdateGbRomInfo(string romPath, GbAdapter adapter)
    {
        string name = Path.GetFileName(romPath);
        if (RomInfoText != null)
            RomInfoText.Text = adapter.RomSummary ?? $"GB: {name}";
        UpdateRomRegionHint(ConsoleRegion.Auto);
        _romRegionKey = null;
        _romSegaCdKey = null;
        _segaCdRamCartEnabled = false;
        _segaCdLoadCdToRam = false;
        _segaCdForceNoDisc = false;
        UpdateSegaCdOptionsUi();
    }

    private void UpdatePsxRomInfo(string romPath)
    {
        ApplyPsxSbiSelectionForRom(romPath);
        if (RomInfoText == null)
            return;

        var info = TryBuildPsxRomInfo(romPath);
        RomInfoText.Text = info ?? "PSX ROM loaded.";
        UpdateRomRegionHint(ConsoleRegion.Auto);
        _romRegionKey = null;
        _romSegaCdKey = null;
        _segaCdRamCartEnabled = false;
        _segaCdLoadCdToRam = false;
        _segaCdForceNoDisc = false;
        UpdateSegaCdOptionsUi();
    }

    private void UpdateSega32XRomInfo(EutherDrive.Core.Sega32XAdapter adapter)
    {
        adapter.SetRegionOverride(RegionOverride);
        if (RomInfoText != null)
            RomInfoText.Text = adapter.RomSummary ?? "32X ROM loaded.";
        UpdateRomRegionHint(ConsoleRegion.Auto);
        _romRegionKey = null;
        _romSegaCdKey = null;
        _segaCdRamCartEnabled = false;
        _segaCdLoadCdToRam = false;
        _segaCdForceNoDisc = false;
        UpdateSegaCdOptionsUi();
    }

    private void UpdateDeco32RomInfo(string romPath, Deco32Adapter adapter)
    {
        if (RomInfoText != null)
        {
            string name = Path.GetFileName(romPath);
            string identity = adapter.RomIdentity?.Name ?? name;
            RomInfoText.Text = $"Data East Deco32: {identity} | Night Slashers";
        }
        UpdateRomRegionHint(ConsoleRegion.Auto);
        _romRegionKey = null;
        _romSegaCdKey = null;
        _segaCdRamCartEnabled = false;
        _segaCdLoadCdToRam = false;
        _segaCdForceNoDisc = false;
        UpdateSegaCdOptionsUi();
    }

    private void UpdateN64RomInfo(string romPath, N64Adapter adapter)
    {
        if (RomInfoText == null)
            return;

        string name = Path.GetFileName(romPath);
        var frame = adapter.GetFrameBuffer(out int width, out int height, out _);
        string video = frame.IsEmpty ? "video pending" : $"{width}x{height}";
        RomInfoText.Text = $"N64: {name} | {video}";
        UpdateRomRegionHint(ConsoleRegion.Auto);
        _romRegionKey = null;
        _romSegaCdKey = null;
        _segaCdRamCartEnabled = false;
        _segaCdLoadCdToRam = false;
        _segaCdForceNoDisc = false;
        UpdateSegaCdOptionsUi();
    }

    private void UpdateSegaCdRomInfo(EutherDrive.Core.SegaCd.SegaCdAdapter adapter, string romPath)
    {
        if (RomInfoText == null)
            return;

        var sb = new StringBuilder();
        sb.AppendLine("ROM");
        sb.AppendLine(romPath);

        var info = adapter.DiscInfo;
        if (info != null)
        {
            if (!string.IsNullOrWhiteSpace(info.Title))
                sb.AppendLine($"Title: {info.Title}");
            if (!string.IsNullOrWhiteSpace(info.Serial))
                sb.AppendLine($"Serial: {info.Serial}");
            if (!string.IsNullOrWhiteSpace(info.Region))
                sb.AppendLine($"Region: {info.Region}");
        }

        string? biosPath = EutherDrive.Core.SegaCd.SegaCdBios.ResolvePath(adapter.RegionHint);
        if (!string.IsNullOrWhiteSpace(biosPath))
            sb.AppendLine($"BIOS: {biosPath}");

        RomInfoText.Text = sb.ToString().TrimEnd();
        UpdateRomRegionHint(adapter.RegionHint);
        _romRegionKey = null;

        PrepareSegaCdOptionsForRom(romPath, adapter.DiscInfo);
        UpdateSegaCdOptionsUi();
        ApplySegaCdOptionsToCore(adapter);
    }

    private void PrepareSegaCdOptionsForRom(string? romPath, EutherDrive.Core.SegaCd.SegaCdDiscInfo? info)
    {
        if (info == null && !string.IsNullOrWhiteSpace(romPath))
            info = EutherDrive.Core.SegaCd.SegaCdDiscInfo.Read(romPath);
        _romSegaCdKey = GetSegaCdRomKey(info, romPath);
        if (!string.IsNullOrWhiteSpace(_romSegaCdKey))
        {
            _segaCdRamCartEnabled = _romSegaCdRamCartOverrides.TryGetValue(_romSegaCdKey, out var ramCart)
                ? ramCart
                : true;
            _segaCdLoadCdToRam = _romSegaCdLoadCdToRamOverrides.TryGetValue(_romSegaCdKey, out var loadCd)
                && loadCd;
            _segaCdForceNoDisc = _romSegaCdForceNoDiscOverrides.TryGetValue(_romSegaCdKey, out var forceNoDisc)
                && forceNoDisc;
        }
        else
        {
            _segaCdRamCartEnabled = true;
            _segaCdLoadCdToRam = false;
            _segaCdForceNoDisc = false;
        }
    }

    private void UpdateSegaCdOptionsUi()
    {
        bool enabled = _core is EutherDrive.Core.SegaCd.SegaCdAdapter;
        _segaCdOptionsUiUpdating = true;
        try
        {
            if (SegaCdRamCartCheck != null)
            {
                SegaCdRamCartCheck.IsEnabled = enabled;
                SegaCdRamCartCheck.IsChecked = enabled && _segaCdRamCartEnabled;
            }
            if (SegaCdLoadCdToRamCheck != null)
            {
                SegaCdLoadCdToRamCheck.IsEnabled = enabled;
                SegaCdLoadCdToRamCheck.IsChecked = enabled && _segaCdLoadCdToRam;
            }
            if (SegaCdForceNoDiscCheck != null)
            {
                SegaCdForceNoDiscCheck.IsEnabled = enabled;
                SegaCdForceNoDiscCheck.IsChecked = enabled && _segaCdForceNoDisc;
            }
            if (SegaCdOptionsInfo != null)
                SegaCdOptionsInfo.IsVisible = enabled;
        }
        finally
        {
            _segaCdOptionsUiUpdating = false;
        }
    }

    private void ApplySegaCdOptionsToCore(EutherDrive.Core.SegaCd.SegaCdAdapter adapter)
    {
        adapter.EnableRamCartridge = _segaCdRamCartEnabled;
        adapter.LoadCdIntoRam = _segaCdLoadCdToRam;
        adapter.ForceNoDisc = _segaCdForceNoDisc;
    }

    private bool CanApplySegaCdOptionsLive()
    {
        return _core is EutherDrive.Core.SegaCd.SegaCdAdapter
            && !_emuRunning
            && (_emuThread == null || !_emuThread.IsAlive);
    }

    private void ApplySegaCdOptionLiveOrDefer(Action<EutherDrive.Core.SegaCd.SegaCdAdapter> apply)
    {
        if (_core is not EutherDrive.Core.SegaCd.SegaCdAdapter segaCd)
            return;

        if (CanApplySegaCdOptionsLive())
        {
            apply(segaCd);
            return;
        }

        if (StatusText != null)
            StatusText.Text = "Sega CD option saved; restart to apply";
    }

    private static string? GetSegaCdRomKey(EutherDrive.Core.SegaCd.SegaCdDiscInfo? info, string? romPath)
    {
        string serial = info?.Serial?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(serial))
            return $"scd:serial:{serial}";

        if (string.IsNullOrWhiteSpace(romPath))
            return null;

        try
        {
            return $"path:{Path.GetFullPath(romPath)}";
        }
        catch
        {
            return $"path:{romPath}";
        }
    }

    private void OnSegaCdRamCartToggle(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_segaCdOptionsUiUpdating)
            return;
        bool enabled = SegaCdRamCartCheck?.IsChecked == true;
        _segaCdRamCartEnabled = enabled;
        if (!string.IsNullOrWhiteSpace(_romSegaCdKey))
        {
            if (enabled)
                _romSegaCdRamCartOverrides[_romSegaCdKey] = true;
            else
                _romSegaCdRamCartOverrides.Remove(_romSegaCdKey);
        }
        ApplySegaCdOptionLiveOrDefer(segaCd => segaCd.EnableRamCartridge = enabled);
        SaveSettings();
    }

    private void OnSegaCdLoadCdToRamToggle(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_segaCdOptionsUiUpdating)
            return;
        bool enabled = SegaCdLoadCdToRamCheck?.IsChecked == true;
        _segaCdLoadCdToRam = enabled;
        if (!string.IsNullOrWhiteSpace(_romSegaCdKey))
        {
            if (enabled)
                _romSegaCdLoadCdToRamOverrides[_romSegaCdKey] = true;
            else
                _romSegaCdLoadCdToRamOverrides.Remove(_romSegaCdKey);
        }
        ApplySegaCdOptionLiveOrDefer(segaCd => segaCd.LoadCdIntoRam = enabled);
        SaveSettings();
    }

    private void OnSegaCdForceNoDiscToggle(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_segaCdOptionsUiUpdating)
            return;
        bool enabled = SegaCdForceNoDiscCheck?.IsChecked == true;
        _segaCdForceNoDisc = enabled;
        if (!string.IsNullOrWhiteSpace(_romSegaCdKey))
        {
            if (enabled)
                _romSegaCdForceNoDiscOverrides[_romSegaCdKey] = true;
            else
                _romSegaCdForceNoDiscOverrides.Remove(_romSegaCdKey);
        }
        ApplySegaCdOptionLiveOrDefer(segaCd => segaCd.ForceNoDisc = enabled);
        SaveSettings();
    }

    private void UpdateRomRegionHintText()
    {
        if (RomRegionHintText != null)
            RomRegionHintText.Text = $"ROM suggests: {RomRegionHint}";
    }

    private static string? GetRomRegionKey(RomInfo info)
    {
        string serial = info.SerialNumber?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(serial))
            return null;
        return $"serial:{serial}";
    }

    private static string? TryBuildPsxRomInfo(string romPath)
    {
        try
        {
            var discInfo = PsxDiscInfo.Read(romPath);
            if (discInfo == null)
            {
                string? fallbackId = TryDiscIdFromPath(romPath);
                if (fallbackId == null)
                    return null;

                var sbFallback = new StringBuilder();
                sbFallback.AppendLine("ROM");
                sbFallback.AppendLine(romPath);
                sbFallback.AppendLine($"ID: {fallbackId}");
                string? region = PsxDiscInfo.MapRegionFromDiscId(fallbackId);
                if (!string.IsNullOrWhiteSpace(region))
                    sbFallback.AppendLine($"Region: {region}");
                string? sbiName = string.IsNullOrWhiteSpace(PsxAdapter.SubchannelPatchPath)
                    ? null
                    : Path.GetFileName(PsxAdapter.SubchannelPatchPath);
                if (!string.IsNullOrWhiteSpace(sbiName))
                    sbFallback.AppendLine($"SBI: {sbiName}");
                if (!string.IsNullOrWhiteSpace(PsxAdapter.BiosPath))
                    sbFallback.AppendLine($"BIOS: {PsxAdapter.BiosPath}");
                return sbFallback.ToString().TrimEnd();
            }

            var sb = new StringBuilder();
            sb.AppendLine("ROM");
            sb.AppendLine(romPath);
            if (!string.IsNullOrWhiteSpace(discInfo.VolumeId))
                sb.AppendLine($"Title: {discInfo.VolumeId}");
            if (!string.IsNullOrWhiteSpace(discInfo.DiscId))
            {
                sb.AppendLine($"ID: {discInfo.DiscId}");
                if (!string.IsNullOrWhiteSpace(discInfo.Region))
                    sb.AppendLine($"Region: {discInfo.Region}");
            }
            if (!string.IsNullOrWhiteSpace(discInfo.BootFile))
            {
                sb.AppendLine($"Boot: {discInfo.BootFile}");
                string? bootId = PsxDiscInfo.ExtractDiscIdFromBootFile(discInfo.BootFile);
                if (!string.IsNullOrWhiteSpace(bootId) &&
                    !string.Equals(bootId, discInfo.DiscId, StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine($"Boot ID: {bootId}");
                }
            }
            string? sbi = string.IsNullOrWhiteSpace(PsxAdapter.SubchannelPatchPath)
                ? null
                : Path.GetFileName(PsxAdapter.SubchannelPatchPath);
            if (!string.IsNullOrWhiteSpace(sbi))
                sb.AppendLine($"SBI: {sbi}");
            if (!string.IsNullOrWhiteSpace(PsxAdapter.BiosPath))
                sb.AppendLine($"BIOS: {PsxAdapter.BiosPath}");
            return sb.ToString().TrimEnd();
        }
        catch
        {
            return null;
        }
    }

    private static string? TryDiscIdFromPath(string romPath)
    {
        if (string.IsNullOrWhiteSpace(romPath))
            return null;
        string name = Path.GetFileNameWithoutExtension(romPath).ToUpperInvariant();
        string[] prefixes = { "SLUS", "SLES", "SLPS", "SCUS", "SCES", "SCPS" };
        foreach (string prefix in prefixes)
        {
            int idx = name.IndexOf(prefix, StringComparison.Ordinal);
            if (idx < 0)
                continue;

            int end = idx + prefix.Length;
            while (end < name.Length && (char.IsDigit(name[end]) || name[end] == '-' || name[end] == '_'))
                end++;

            string id = name.Substring(idx, end - idx);
            return id;
        }
        return null;
    }

    private sealed class PsxDiscInfo
    {
        public string? VolumeId { get; init; }
        public string? DiscId { get; init; }
        public string? BootFile { get; init; }
        public string? Region { get; init; }

        public static PsxDiscInfo? Read(string romPath)
        {
            if (string.IsNullOrWhiteSpace(romPath))
                return null;

            string path = CueSheetResolver.ResolveFirstReferencedPath(romPath) ?? romPath;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".exe")
                return ReadPsxExe(path);

            using var stream = File.OpenRead(path);
            int sectorSize = GuessSectorSize(stream.Length);
            if (sectorSize <= 0)
                return null;

            byte[] pvd = ReadSector(stream, 16, sectorSize);
            if (pvd.Length < 2048 || pvd[0] != 1 || Encoding.ASCII.GetString(pvd, 1, 5) != "CD001")
                return null;

            string volumeId = ReadAscii(pvd, 40, 32).Trim();
            var root = ReadDirectoryRecord(pvd, 156);
            if (root == null)
                return new PsxDiscInfo { VolumeId = volumeId };

            var systemCnf = FindFileInDirectory(stream, sectorSize, root.Value, "SYSTEM.CNF");
            string? bootFile = null;
            string? discId = null;
            string? region = null;
            if (systemCnf != null)
            {
                string text = Encoding.ASCII.GetString(systemCnf);
                bootFile = ExtractBootPath(text);
                discId = ExtractDiscId(bootFile);
                region = MapRegionFromDiscId(discId);
            }

            return new PsxDiscInfo
            {
                VolumeId = volumeId,
                BootFile = bootFile,
                DiscId = discId,
                Region = region
            };
        }

        private static PsxDiscInfo? ReadPsxExe(string path)
        {
            using var stream = File.OpenRead(path);
            if (stream.Length < 0x800)
                return null;
            byte[] header = new byte[0x800];
            stream.Read(header, 0, header.Length);
            string magic = Encoding.ASCII.GetString(header, 0, 8);
            if (!magic.StartsWith("PS-X EXE", StringComparison.Ordinal))
                return null;
            string title = ReadAscii(header, 0x10, 0x3C).Trim();
            return new PsxDiscInfo { VolumeId = title };
        }

        private static int GuessSectorSize(long length)
        {
            if (length <= 0)
                return 0;
            if (length % 2352 == 0)
                return 2352;
            if (length % 2048 == 0)
                return 2048;
            return 2048;
        }

        private static byte[] ReadSector(Stream stream, int lba, int sectorSize)
        {
            byte[] buffer = new byte[2048];
            long offset = sectorSize == 2352
                ? (long)lba * 2352 + 24
                : (long)lba * 2048;
            stream.Seek(offset, SeekOrigin.Begin);
            stream.Read(buffer, 0, buffer.Length);
            return buffer;
        }

        private static (int Lba, int Size)? ReadDirectoryRecord(byte[] sector, int offset)
        {
            if (offset < 0 || offset >= sector.Length)
                return null;
            int len = sector[offset];
            if (len <= 0 || offset + len > sector.Length)
                return null;
            int lba = BitConverter.ToInt32(sector, offset + 2);
            int size = BitConverter.ToInt32(sector, offset + 10);
            return (lba, size);
        }

        private static byte[]? FindFileInDirectory(Stream stream, int sectorSize, (int Lba, int Size) dir, string fileName)
        {
            int remaining = dir.Size;
            int lba = dir.Lba;
            string target = fileName.ToUpperInvariant();
            while (remaining > 0)
            {
                byte[] sector = ReadSector(stream, lba, sectorSize);
                int offset = 0;
                while (offset < sector.Length)
                {
                    int len = sector[offset];
                    if (len == 0)
                        break;
                    int entryLba = BitConverter.ToInt32(sector, offset + 2);
                    int entrySize = BitConverter.ToInt32(sector, offset + 10);
                    int nameLen = sector[offset + 32];
                    string name = Encoding.ASCII.GetString(sector, offset + 33, nameLen);
                    name = name.TrimEnd(';', '1').ToUpperInvariant();
                    if (name == target)
                        return ReadFile(stream, sectorSize, entryLba, entrySize);
                    offset += len;
                }
                remaining -= sector.Length;
                lba++;
            }
            return null;
        }

        private static byte[] ReadFile(Stream stream, int sectorSize, int lba, int size)
        {
            byte[] data = new byte[size];
            int offset = 0;
            int remaining = size;
            int currentLba = lba;
            while (remaining > 0)
            {
                byte[] sector = ReadSector(stream, currentLba, sectorSize);
                int toCopy = Math.Min(remaining, sector.Length);
                Buffer.BlockCopy(sector, 0, data, offset, toCopy);
                remaining -= toCopy;
                offset += toCopy;
                currentLba++;
            }
            return data;
        }

        private static string ReadAscii(byte[] data, int offset, int length)
        {
            if (offset < 0 || offset + length > data.Length)
                return string.Empty;
            return Encoding.ASCII.GetString(data, offset, length).TrimEnd('\0', ' ');
        }

        private static string? ExtractBootPath(string text)
        {
            foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = line.Trim();
                if (!trimmed.StartsWith("BOOT", StringComparison.OrdinalIgnoreCase))
                    continue;
                int idx = trimmed.IndexOf("cdrom:", StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                    continue;
                int start = trimmed.IndexOf('\\', idx);
                if (start < 0)
                    continue;
                int end = trimmed.IndexOf(';', start);
                string path = end > start ? trimmed.Substring(start + 1, end - start - 1) : trimmed.Substring(start + 1);
                return path.Trim();
            }
            return null;
        }

        private static string? ExtractDiscId(string? bootFile)
        {
            if (string.IsNullOrWhiteSpace(bootFile))
                return null;
            string upper = bootFile.ToUpperInvariant();
            string file = upper;
            int slash = file.LastIndexOfAny(new[] { '\\', '/' });
            if (slash >= 0 && slash + 1 < file.Length)
                file = file.Substring(slash + 1);

            file = file.Replace(';', '\0').TrimEnd('\0');
            file = file.Trim();
            if (file.StartsWith("SL") || file.StartsWith("SC"))
                return file;
            return null;
        }

        public static string? ExtractDiscIdFromBootFile(string? bootFile) => ExtractDiscId(bootFile);

        public static string? MapRegionFromDiscId(string? discId)
        {
            if (string.IsNullOrWhiteSpace(discId))
                return null;
            if (discId.StartsWith("SLUS", StringComparison.OrdinalIgnoreCase) || discId.StartsWith("SCUS", StringComparison.OrdinalIgnoreCase))
                return "NTSC-U";
            if (discId.StartsWith("SLES", StringComparison.OrdinalIgnoreCase) || discId.StartsWith("SCES", StringComparison.OrdinalIgnoreCase))
                return "PAL";
            if (discId.StartsWith("SLPS", StringComparison.OrdinalIgnoreCase) || discId.StartsWith("SCPS", StringComparison.OrdinalIgnoreCase))
                return "NTSC-J";
            return null;
        }
    }

    private void UpdateRegionOverrideCombo()
    {
        if (RegionOverrideCombo == null)
            return;

        _regionOverrideUpdating = true;
        try
        {
            foreach (var item in RegionOverrideCombo.Items.Cast<ComboBoxItem>())
            {
                if (string.Equals(item.Tag?.ToString(), RegionOverride.ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    RegionOverrideCombo.SelectedItem = item;
                    return;
                }
            }
        }
        finally
        {
            _regionOverrideUpdating = false;
        }
    }

    private void UpdateFrameRateCombo()
    {
        _frameRateUpdating = true;
        try
        {
            UpdateComboSelection(FrameRateCombo, _frameRateMode.ToString());
            UpdateComboSelection(PsxFrameRateCombo, _frameRateMode.ToString());
        }
        finally
        {
            _frameRateUpdating = false;
        }
    }

    private void UpdatePsxVideoStandardCombo()
    {
        _psxVideoStandardUpdating = true;
        try
        {
            UpdateComboSelection(PsxVideoStandardCombo, _psxVideoStandardMode.ToString());
        }
        finally
        {
            _psxVideoStandardUpdating = false;
        }
    }

    private static FrameRateMode ParseFrameRateMode(string? tag)
    {
        return tag switch
        {
            "Hz50" => FrameRateMode.Hz50,
            "Hz60" => FrameRateMode.Hz60,
            _ => FrameRateMode.Auto
        };
    }

    private static void UpdateComboSelection(ComboBox? combo, string tag)
    {
        if (combo == null)
            return;

        foreach (var item in combo.Items.Cast<ComboBoxItem>())
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    private void UpdateYmResampleUi()
    {
        if (YmResampleCombo == null)
            return;
        foreach (var item in YmResampleCombo.Items)
        {
            if (item is ComboBoxItem combo && combo.Tag is string tag)
            {
                bool isLinear = string.Equals(tag, "linear", StringComparison.OrdinalIgnoreCase);
                if (isLinear == _ymResampleLinear)
                {
                    YmResampleCombo.SelectedItem = item;
                    return;
                }
            }
        }
    }

    private void UpdateZ80CyclesMultUi()
    {
        if (Z80CyclesMultTextBox == null)
            return;
        Z80CyclesMultTextBox.Text = _z80CyclesMult.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
    }

    public enum GamepadButton
    {
        None = 0,
        A = 1,
        B = 2,
        X = 3,
        Y = 4,
        LeftShoulder = 5,
        RightShoulder = 6,
        LeftTrigger = 7,
        RightTrigger = 8,
        Back = 9,
        Start = 10,
        LeftThumb = 11,
        RightThumb = 12,
        DPadUp = 13,
        DPadDown = 14,
        DPadLeft = 15,
        DPadRight = 16,
    }

    public sealed class InputMappingSet
    {
        public Dictionary<string, Key> KeyboardMappings { get; set; } = new();
        public Dictionary<string, GamepadButton> GamepadMappings { get; set; } = new();
        public Dictionary<string, GamepadButton> Gamepad2Mappings { get; set; } = new();
    }

    public sealed class InputMappingSettings
    {
        public InputMappingSet MdSms { get; set; } = new();
        public InputMappingSet Snes { get; set; } = new();
        public InputMappingSet Pce { get; set; } = new();
        public InputMappingSet Psx { get; set; } = new();
        public InputMappingSet Arcade { get; set; } = new();

        // Legacy accessors (MD/SMS)
        public Dictionary<string, Key> KeyboardMappings
        {
            get => MdSms.KeyboardMappings;
            set => MdSms.KeyboardMappings = value ?? new();
        }

        public Dictionary<string, GamepadButton> GamepadMappings
        {
            get => MdSms.GamepadMappings;
            set => MdSms.GamepadMappings = value ?? new();
        }

        public Dictionary<string, GamepadButton> Gamepad2Mappings
        {
            get => MdSms.Gamepad2Mappings;
            set => MdSms.Gamepad2Mappings = value ?? new();
        }

        public InputMappingSettings()
        {
            ApplyMdSmsDefaults(MdSms);
            ApplySnesDefaults(Snes);
            ApplyPceDefaults(Pce);
            ApplyPsxDefaults(Psx);
            ApplyArcadeDefaults(Arcade);
        }

        private static void ApplyMdSmsDefaults(InputMappingSet set)
        {
            set.KeyboardMappings["Up"] = Key.Up;
            set.KeyboardMappings["Down"] = Key.Down;
            set.KeyboardMappings["Left"] = Key.Left;
            set.KeyboardMappings["Right"] = Key.Right;
            set.KeyboardMappings["A"] = Key.Z;
            set.KeyboardMappings["B"] = Key.X;
            set.KeyboardMappings["C"] = Key.C;
            set.KeyboardMappings["Start"] = Key.Enter;
            set.KeyboardMappings["Pause"] = Key.Enter;
            set.KeyboardMappings["X"] = Key.A;
            set.KeyboardMappings["Y"] = Key.S;
            set.KeyboardMappings["Z"] = Key.D;
            set.KeyboardMappings["Mode"] = Key.LeftShift;

            set.GamepadMappings["Up"] = GamepadButton.DPadUp;
            set.GamepadMappings["Down"] = GamepadButton.DPadDown;
            set.GamepadMappings["Left"] = GamepadButton.DPadLeft;
            set.GamepadMappings["Right"] = GamepadButton.DPadRight;
            set.GamepadMappings["A"] = GamepadButton.A;
            set.GamepadMappings["B"] = GamepadButton.B;
            set.GamepadMappings["C"] = GamepadButton.X;
            set.GamepadMappings["Start"] = GamepadButton.Start;
            set.GamepadMappings["Pause"] = GamepadButton.Start;
            set.GamepadMappings["X"] = GamepadButton.Y;
            set.GamepadMappings["Y"] = GamepadButton.LeftShoulder;
            set.GamepadMappings["Z"] = GamepadButton.RightShoulder;
            set.GamepadMappings["Mode"] = GamepadButton.Back;

            // Gamepad 2 mappings start empty to avoid accidental P2 input.
        }

        private static void ApplySnesDefaults(InputMappingSet set)
        {
            set.KeyboardMappings["Up"] = Key.Up;
            set.KeyboardMappings["Down"] = Key.Down;
            set.KeyboardMappings["Left"] = Key.Left;
            set.KeyboardMappings["Right"] = Key.Right;
            set.KeyboardMappings["B"] = Key.Z;
            set.KeyboardMappings["A"] = Key.X;
            set.KeyboardMappings["Y"] = Key.A;
            set.KeyboardMappings["X"] = Key.S;
            set.KeyboardMappings["L"] = Key.Q;
            set.KeyboardMappings["R"] = Key.W;
            set.KeyboardMappings["Start"] = Key.Enter;
            set.KeyboardMappings["Select"] = Key.RightShift;

            set.GamepadMappings["Up"] = GamepadButton.DPadUp;
            set.GamepadMappings["Down"] = GamepadButton.DPadDown;
            set.GamepadMappings["Left"] = GamepadButton.DPadLeft;
            set.GamepadMappings["Right"] = GamepadButton.DPadRight;
            set.GamepadMappings["B"] = GamepadButton.A;
            set.GamepadMappings["A"] = GamepadButton.B;
            set.GamepadMappings["Y"] = GamepadButton.X;
            set.GamepadMappings["X"] = GamepadButton.Y;
            set.GamepadMappings["L"] = GamepadButton.LeftShoulder;
            set.GamepadMappings["R"] = GamepadButton.RightShoulder;
            set.GamepadMappings["Start"] = GamepadButton.Start;
            set.GamepadMappings["Select"] = GamepadButton.Back;
        }

        private static void ApplyPceDefaults(InputMappingSet set)
        {
            set.KeyboardMappings["Up"] = Key.Up;
            set.KeyboardMappings["Down"] = Key.Down;
            set.KeyboardMappings["Left"] = Key.Left;
            set.KeyboardMappings["Right"] = Key.Right;
            set.KeyboardMappings["A"] = Key.Z;
            set.KeyboardMappings["B"] = Key.X;
            set.KeyboardMappings["C"] = Key.C;
            set.KeyboardMappings["X"] = Key.A;
            set.KeyboardMappings["Y"] = Key.S;
            set.KeyboardMappings["Z"] = Key.D;
            set.KeyboardMappings["Start"] = Key.Enter;
            set.KeyboardMappings["Select"] = Key.RightShift;

            set.GamepadMappings["Up"] = GamepadButton.DPadUp;
            set.GamepadMappings["Down"] = GamepadButton.DPadDown;
            set.GamepadMappings["Left"] = GamepadButton.DPadLeft;
            set.GamepadMappings["Right"] = GamepadButton.DPadRight;
            set.GamepadMappings["A"] = GamepadButton.B;
            set.GamepadMappings["B"] = GamepadButton.A;
            set.GamepadMappings["C"] = GamepadButton.X;
            set.GamepadMappings["X"] = GamepadButton.Y;
            set.GamepadMappings["Y"] = GamepadButton.LeftShoulder;
            set.GamepadMappings["Z"] = GamepadButton.RightShoulder;
            set.GamepadMappings["Start"] = GamepadButton.Start;
            set.GamepadMappings["Select"] = GamepadButton.Back;
        }

        private static void ApplyPsxDefaults(InputMappingSet set)
        {
            set.KeyboardMappings["Up"] = Key.Up;
            set.KeyboardMappings["Down"] = Key.Down;
            set.KeyboardMappings["Left"] = Key.Left;
            set.KeyboardMappings["Right"] = Key.Right;
            set.KeyboardMappings["A"] = Key.Z;       // Cross
            set.KeyboardMappings["B"] = Key.X;       // Circle
            set.KeyboardMappings["C"] = Key.C;       // Square
            set.KeyboardMappings["X"] = Key.A;       // Triangle
            set.KeyboardMappings["Y"] = Key.Q;       // L1
            set.KeyboardMappings["L2"] = Key.D1;     // L2
            set.KeyboardMappings["Z"] = Key.W;       // R1
            set.KeyboardMappings["R2"] = Key.D3;     // R2
            set.KeyboardMappings["Start"] = Key.Enter;
            set.KeyboardMappings["Mode"] = Key.RightShift; // Select

            set.GamepadMappings["Up"] = GamepadButton.DPadUp;
            set.GamepadMappings["Down"] = GamepadButton.DPadDown;
            set.GamepadMappings["Left"] = GamepadButton.DPadLeft;
            set.GamepadMappings["Right"] = GamepadButton.DPadRight;
            set.GamepadMappings["A"] = GamepadButton.A;
            set.GamepadMappings["B"] = GamepadButton.B;
            set.GamepadMappings["C"] = GamepadButton.X;
            set.GamepadMappings["X"] = GamepadButton.Y;
            set.GamepadMappings["Y"] = GamepadButton.LeftShoulder;
            set.GamepadMappings["L2"] = GamepadButton.LeftTrigger;
            set.GamepadMappings["Z"] = GamepadButton.RightShoulder;
            set.GamepadMappings["R2"] = GamepadButton.RightTrigger;
            set.GamepadMappings["Start"] = GamepadButton.Start;
            set.GamepadMappings["Mode"] = GamepadButton.Back;
        }

        private static void ApplyArcadeDefaults(InputMappingSet set)
        {
            set.KeyboardMappings["Up"] = Key.Up;
            set.KeyboardMappings["Down"] = Key.Down;
            set.KeyboardMappings["Left"] = Key.Left;
            set.KeyboardMappings["Right"] = Key.Right;
            set.KeyboardMappings["A"] = Key.Z;
            set.KeyboardMappings["B"] = Key.X;
            set.KeyboardMappings["C"] = Key.C;
            set.KeyboardMappings["X"] = Key.A;
            set.KeyboardMappings["Y"] = Key.S;
            set.KeyboardMappings["Z"] = Key.D;
            set.KeyboardMappings["Start"] = Key.Enter;
            set.KeyboardMappings["Coin"] = Key.D5;

            set.GamepadMappings["Up"] = GamepadButton.DPadUp;
            set.GamepadMappings["Down"] = GamepadButton.DPadDown;
            set.GamepadMappings["Left"] = GamepadButton.DPadLeft;
            set.GamepadMappings["Right"] = GamepadButton.DPadRight;
            set.GamepadMappings["A"] = GamepadButton.A;
            set.GamepadMappings["B"] = GamepadButton.B;
            set.GamepadMappings["C"] = GamepadButton.X;
            set.GamepadMappings["X"] = GamepadButton.Y;
            set.GamepadMappings["Y"] = GamepadButton.LeftShoulder;
            set.GamepadMappings["Z"] = GamepadButton.RightShoulder;
            set.GamepadMappings["Start"] = GamepadButton.Start;
            set.GamepadMappings["Coin"] = GamepadButton.Back;
        }
    }

    private sealed class MappingItem
    {
        public string Action { get; set; } = "";
        public string ActionDisplay { get; set; } = "";
        public string? ActionSymbol { get; set; }
        public IBrush? ActionSymbolBrush { get; set; }
        public Key KeyboardKey { get; set; }
        public GamepadButton GamepadButton1 { get; set; }
        public GamepadButton GamepadButton2 { get; set; }
        public Button? KeyboardButton { get; set; }
        public Button? Gamepad1ButtonControl { get; set; }
        public Button? Gamepad2ButtonControl { get; set; }
    }

    private sealed class InputMappingDialog : Window
    {
        private enum RecordingDevice
        {
            Keyboard,
            Gamepad1,
            Gamepad2
        }

        public InputMappingSettings Mappings { get; }
        private readonly List<MappingItem> _mdItems = new();
        private readonly List<MappingItem> _snesItems = new();
        private readonly List<MappingItem> _pceItems = new();
        private readonly List<MappingItem> _psxItems = new();
        private readonly List<MappingItem> _arcadeItems = new();
        private MappingItem? _currentlyRecording;
        private TextBlock? _recordingHint;
        private readonly Func<GamepadButton?>? _gamepad1ButtonProvider;
        private readonly Func<GamepadButton?>? _gamepad2ButtonProvider;
        private DispatcherTimer? _gamepadPollTimer;
        private RecordingDevice _recordingDevice = RecordingDevice.Keyboard;
        private readonly double _uiScale;

        public InputMappingDialog(InputMappingSettings currentMappings, double uiScale, Func<GamepadButton?>? gamepad1ButtonProvider = null, Func<GamepadButton?>? gamepad2ButtonProvider = null)
        {
            Mappings = currentMappings;
            _uiScale = uiScale;
            _gamepad1ButtonProvider = gamepad1ButtonProvider;
            _gamepad2ButtonProvider = gamepad2ButtonProvider;
            Title = "Input Settings";
            Width = ScaleDialogSize(860, _uiScale);
            Height = ScaleDialogSize(600, _uiScale);
            Background = new SolidColorBrush(Color.Parse("#0F1216"));
            WindowStartupLocation = WindowStartupLocation.CenterOwner;

            BuildMappingItems(Mappings.MdSms, _mdItems, new[] { "Up", "Down", "Left", "Right", "A", "B", "C", "Start", "Pause", "X", "Y", "Z", "Mode" });
            BuildMappingItems(Mappings.Snes, _snesItems, new[] { "Up", "Down", "Left", "Right", "A", "B", "X", "Y", "L", "R", "Start", "Select" });
            BuildMappingItems(Mappings.Pce, _pceItems, new[] { "Up", "Down", "Left", "Right", "A", "B", "C", "X", "Y", "Z", "Start", "Select" });
            BuildMappingItems(Mappings.Psx, _psxItems, s_psxActionDefinitions);
            BuildMappingItems(Mappings.Arcade, _arcadeItems, s_arcadeActionDefinitions);

            BuildUi();
        }

        private void BuildUi()
        {
            var stack = new StackPanel { Spacing = 10, Margin = new Thickness(16) };
            stack.Children.Add(new TextBlock
            {
                Text = "Input Mappings",
                FontSize = 18,
                FontWeight = Avalonia.Media.FontWeight.Bold
            });

            stack.Children.Add(new TextBlock
            {
                Text = "Click on a key binding to change it. Press any key or gamepad button while recording.",
                TextWrapping = TextWrapping.Wrap
            });

            _recordingHint = new TextBlock
            {
                Text = "",
                Foreground = new SolidColorBrush(Colors.Yellow),
                IsVisible = false
            };
            stack.Children.Add(_recordingHint);

            var tabControl = new TabControl();
            tabControl.Items.Add(new TabItem
            {
                Header = "MD/SMS",
                Content = BuildMappingGrid(_mdItems)
            });
            tabControl.Items.Add(new TabItem
            {
                Header = "Arcade/Neo Geo",
                Content = BuildMappingGrid(_arcadeItems)
            });
            tabControl.Items.Add(new TabItem
            {
                Header = "SNES/NES",
                Content = BuildMappingGrid(_snesItems)
            });
            tabControl.Items.Add(new TabItem
            {
                Header = "PCE",
                Content = BuildMappingGrid(_pceItems)
            });
            tabControl.Items.Add(new TabItem
            {
                Header = "PSX",
                Content = BuildMappingGrid(_psxItems)
            });

            stack.Children.Add(tabControl);

            var buttonPanel = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 10 };
            var okButton = new Button { Content = "OK", Width = 80 };
            okButton.Click += (s, e) => OnOk();
            var cancelButton = new Button { Content = "Cancel", Width = 80 };
            cancelButton.Click += (s, e) => Close(false);
            buttonPanel.Children.Add(okButton);
            buttonPanel.Children.Add(cancelButton);
            stack.Children.Add(buttonPanel);

            Content = WrapDialogForUiScale(new ScrollViewer { Content = stack }, _uiScale);

            // Hook global key events
            KeyDown += OnDialogKeyDown;

            if (_gamepad1ButtonProvider != null || _gamepad2ButtonProvider != null)
            {
                _gamepadPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                _gamepadPollTimer.Tick += (_, _) => PollGamepadRecording();
                _gamepadPollTimer.Start();
            }

            Closed += (_, _) => _gamepadPollTimer?.Stop();
        }

        private static void AddTextBlock(Grid grid, int row, int col, string text, bool bold)
        {
            var tb = new TextBlock
            {
                Text = text,
                Margin = new Thickness(4),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                FontWeight = bold ? Avalonia.Media.FontWeight.Bold : Avalonia.Media.FontWeight.Normal
            };
            Grid.SetRow(tb, row);
            Grid.SetColumn(tb, col);
            grid.Children.Add(tb);
        }

        private void StartRecording(MappingItem item, RecordingDevice device)
        {
            _currentlyRecording = item;
            _recordingDevice = device;
            if (_recordingHint != null)
            {
                string deviceText = device switch
                {
                    RecordingDevice.Keyboard => "Keyboard",
                    RecordingDevice.Gamepad1 => "Gamepad 1",
                    RecordingDevice.Gamepad2 => "Gamepad 2",
                    _ => "Gamepad"
                };
                string keyText = device == RecordingDevice.Keyboard ? "key" : "button";
                _recordingHint.Text = $"Recording for {item.ActionDisplay} ({deviceText}). Press a {keyText} or Escape to cancel...";
                _recordingHint.IsVisible = true;
            }
            // Focus the window to capture keys
            Focus();
        }

        private void OnDialogKeyDown(object? sender, KeyEventArgs e)
        {
            if (_currentlyRecording == null)
                return;

            // Escape cancels recording
            if (e.Key == Key.Escape)
            {
                _currentlyRecording = null;
                if (_recordingHint != null)
                    _recordingHint.IsVisible = false;
                e.Handled = true;
                return;
            }

            if (_recordingDevice != RecordingDevice.Keyboard)
                return;

            // Update keyboard mapping
            _currentlyRecording.KeyboardKey = e.Key;
            if (_currentlyRecording.KeyboardButton != null)
                _currentlyRecording.KeyboardButton.Content = e.Key.ToString();

            // Stop recording
            _currentlyRecording = null;
            if (_recordingHint != null)
                _recordingHint.IsVisible = false;
            e.Handled = true;
        }

        private void PollGamepadRecording()
        {
            if (_currentlyRecording == null || _recordingDevice == RecordingDevice.Keyboard)
                return;

            Func<GamepadButton?>? provider = _recordingDevice == RecordingDevice.Gamepad1
                ? _gamepad1ButtonProvider
                : _gamepad2ButtonProvider;
            if (provider == null)
                return;
            var button = provider();
            if (!button.HasValue)
                return;

            if (_recordingDevice == RecordingDevice.Gamepad1)
            {
                _currentlyRecording.GamepadButton1 = button.Value;
                if (_currentlyRecording.Gamepad1ButtonControl != null)
                    _currentlyRecording.Gamepad1ButtonControl.Content = button.Value.ToString();
            }
            else if (_recordingDevice == RecordingDevice.Gamepad2)
            {
                _currentlyRecording.GamepadButton2 = button.Value;
                if (_currentlyRecording.Gamepad2ButtonControl != null)
                    _currentlyRecording.Gamepad2ButtonControl.Content = button.Value.ToString();
            }

            _currentlyRecording = null;
            if (_recordingHint != null)
                _recordingHint.IsVisible = false;
        }



        private void OnOk()
        {
            ApplyItemsToMappings(_mdItems, Mappings.MdSms);
            ApplyItemsToMappings(_snesItems, Mappings.Snes);
            ApplyItemsToMappings(_pceItems, Mappings.Pce);
            ApplyItemsToMappings(_psxItems, Mappings.Psx);
            ApplyItemsToMappings(_arcadeItems, Mappings.Arcade);
            Close(true);
        }

        private void BuildMappingItems(InputMappingSet set, List<MappingItem> target, string[] actions)
        {
            foreach (var action in actions)
            {
                set.KeyboardMappings.TryGetValue(action, out Key key);
                set.GamepadMappings.TryGetValue(action, out GamepadButton gp1);
                set.Gamepad2Mappings.TryGetValue(action, out GamepadButton gp2);
                target.Add(new MappingItem
                {
                    Action = action,
                    ActionDisplay = action,
                    KeyboardKey = key,
                    GamepadButton1 = gp1,
                    GamepadButton2 = gp2
                });
            }
        }

        private void BuildMappingItems(InputMappingSet set, List<MappingItem> target, InputActionDefinition[] actions)
        {
            foreach (InputActionDefinition action in actions)
            {
                set.KeyboardMappings.TryGetValue(action.Action, out Key key);
                set.GamepadMappings.TryGetValue(action.Action, out GamepadButton gp1);
                set.Gamepad2Mappings.TryGetValue(action.Action, out GamepadButton gp2);
                target.Add(new MappingItem
                {
                    Action = action.Action,
                    ActionDisplay = action.Display,
                    ActionSymbol = action.Symbol,
                    ActionSymbolBrush = action.SymbolColor != null ? new SolidColorBrush(Color.Parse(action.SymbolColor)) : null,
                    KeyboardKey = key,
                    GamepadButton1 = gp1,
                    GamepadButton2 = gp2
                });
            }
        }

        private static Control BuildActionControl(MappingItem item)
        {
            if (string.IsNullOrWhiteSpace(item.ActionSymbol))
            {
                return new TextBlock
                {
                    Text = item.ActionDisplay,
                    Margin = new Thickness(4),
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                };
            }

            var panel = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 8,
                Margin = new Thickness(4),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            panel.Children.Add(new TextBlock
            {
                Text = item.ActionSymbol,
                FontSize = 18,
                FontWeight = Avalonia.Media.FontWeight.Bold,
                Foreground = item.ActionSymbolBrush ?? new SolidColorBrush(Colors.White),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            });
            panel.Children.Add(new TextBlock
            {
                Text = item.ActionDisplay,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            });
            return panel;
        }

        private Control BuildMappingGrid(List<MappingItem> items)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            AddTextBlock(grid, 0, 0, "Action", true);
            AddTextBlock(grid, 0, 1, "Keyboard Key", true);
            AddTextBlock(grid, 0, 2, "Gamepad 1", true);
            AddTextBlock(grid, 0, 3, "Gamepad 2", true);

            for (int i = 0; i < items.Count; i++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var item = items[i];
                int row = i + 1;

                Control actionControl = BuildActionControl(item);
                Grid.SetRow(actionControl, row);
                Grid.SetColumn(actionControl, 0);
                grid.Children.Add(actionControl);

                var keyButton = new Button
                {
                    Content = item.KeyboardKey.ToString(),
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                    Background = new SolidColorBrush(Color.Parse("#2A313B")),
                    Foreground = new SolidColorBrush(Colors.White)
                };
                keyButton.Click += (s, e) => StartRecording(item, RecordingDevice.Keyboard);
                Grid.SetRow(keyButton, row);
                Grid.SetColumn(keyButton, 1);
                grid.Children.Add(keyButton);
                item.KeyboardButton = keyButton;

                bool gamepad1Enabled = _gamepad1ButtonProvider != null;
                var gp1Button = new Button
                {
                    Content = item.GamepadButton1.ToString(),
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                    Background = new SolidColorBrush(Color.Parse(gamepad1Enabled ? "#2A313B" : "#1A1F26")),
                    Foreground = new SolidColorBrush(gamepad1Enabled ? Colors.White : Colors.Gray),
                    IsEnabled = gamepad1Enabled
                };
                if (gamepad1Enabled)
                    gp1Button.Click += (s, e) => StartRecording(item, RecordingDevice.Gamepad1);
                Grid.SetRow(gp1Button, row);
                Grid.SetColumn(gp1Button, 2);
                grid.Children.Add(gp1Button);
                item.Gamepad1ButtonControl = gp1Button;

                bool gamepad2Enabled = _gamepad2ButtonProvider != null;
                var gp2Button = new Button
                {
                    Content = item.GamepadButton2.ToString(),
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                    Background = new SolidColorBrush(Color.Parse(gamepad2Enabled ? "#2A313B" : "#1A1F26")),
                    Foreground = new SolidColorBrush(gamepad2Enabled ? Colors.White : Colors.Gray),
                    IsEnabled = gamepad2Enabled
                };
                if (gamepad2Enabled)
                    gp2Button.Click += (s, e) => StartRecording(item, RecordingDevice.Gamepad2);
                Grid.SetRow(gp2Button, row);
                Grid.SetColumn(gp2Button, 3);
                grid.Children.Add(gp2Button);
                item.Gamepad2ButtonControl = gp2Button;
            }

            return grid;
        }

        private static void ApplyItemsToMappings(List<MappingItem> items, InputMappingSet set)
        {
            foreach (var item in items)
            {
                set.KeyboardMappings[item.Action] = item.KeyboardKey;
                set.GamepadMappings[item.Action] = item.GamepadButton1;
                set.Gamepad2Mappings[item.Action] = item.GamepadButton2;
            }
        }
    }

    private sealed class UiSettings
    {
        public string? LastRomPath { get; set; }
        public string? SelectedSkinPath { get; set; }
        public string? RomLibraryPath { get; set; }
        public int RomPickerSortIndex { get; set; }
        public int RomPickerStarsFilterIndex { get; set; }
        public string? MachineRoomMp3FolderPath { get; set; }
        public List<string>? RecentRomPaths { get; set; }
        public string? PceBiosPath { get; set; }
        public string? GbaBiosPath { get; set; }
        public string? PsxBiosPath { get; set; }
        public string? NeoGeoBiosPath { get; set; }
        public string? PgmBiosPath { get; set; }
        public RenderBackendMode RenderBackendMode { get; set; } = RenderBackendMode.Bitmap;
        public Dictionary<string, string>? SnesSpecialRomPaths { get; set; }
        public Dictionary<string, string>? RomPsxSbiPaths { get; set; }
        public bool PsxAnalogControllerEnabled { get; set; }
        public bool PsxFastLoadEnabled { get; set; }
        public bool PsxSuperFastBootEnabled { get; set; }
        public PsxVideoStandardMode PsxVideoStandardMode { get; set; } = PsxVideoStandardMode.Auto;
        public int MasterVolumePercent { get; set; } = DefaultMasterVolumePercent;
        public bool MasterVolumeX2Override { get; set; }
        public int MachineRoomMusicVolumePercent { get; set; } = DefaultMachineRoomMusicVolumePercent;
        public int PsgMixPercent { get; set; } = DefaultPsgMixPercent;
        public int YmMixPercent { get; set; } = DefaultYmMixPercent;
        public int NoiseMixPercent { get; set; } = DefaultNoiseMixPercent;
        public bool AudioEnabled { get; set; } = true;
        public bool YmResampleLinear { get; set; } = false;
        public double Z80CyclesMult { get; set; } = 1.0;
        public bool SpeedLockEnabled { get; set; } = true;
        public bool RenderSkipEnabled { get; set; } = false;
        public double SpeedScale { get; set; } = 1.0;
        public bool SmsOverscanEnabled { get; set; } = false;
        public bool AllowDangerousSportTitles { get; set; } = false;
        public List<string>? SportTitleKeywords { get; set; }
        public bool SharpPixelsEnabled { get; set; } = true;
        public bool AdvancedPixelFilterEnabled { get; set; } = false;
        public bool CrtScanlinesEnabled { get; set; } = false;
        public int CrtScanlineStrengthPercent { get; set; } = DefaultCrtScanlineStrengthPercent;
        public bool CrtPowerIntroEnabled { get; set; } = true;
        public double MouseCaptureSensitivity { get; set; } = DefaultMouseCaptureSensitivity;
        public ConsoleRegion DefaultRegionOverride { get; set; } = ConsoleRegion.Auto;
        public Dictionary<string, ConsoleRegion>? RomRegionOverrides { get; set; }
        public Dictionary<string, bool>? RomSegaCdRamCartOverrides { get; set; }
        public Dictionary<string, bool>? RomSegaCdLoadCdToRamOverrides { get; set; }
        public Dictionary<string, bool>? RomSegaCdForceNoDiscOverrides { get; set; }
        public FrameRateMode FrameRateMode { get; set; } = FrameRateMode.Auto;
        public bool UiEffectsEnabled { get; set; } = true;
        public bool BootDisintegrateEnabled { get; set; } = true;
        public double BootDisintegrateIntensity { get; set; } = 0.9;
        public double BootDisintegrateFragmentSize { get; set; } = 0.7;
        public string? RomStartEffect { get; set; } = "boot_disintegrate";
        public InputMappingSettings InputMappings { get; set; } = new();
    }

    private sealed class UiSettingsToml
    {
        public string? LastRomPath { get; set; }
        public string? SelectedSkinPath { get; set; }
        public string? RomLibraryPath { get; set; }
        public int RomPickerSortIndex { get; set; }
        public int RomPickerStarsFilterIndex { get; set; }
        public string? MachineRoomMp3FolderPath { get; set; }
        public List<string>? RecentRomPaths { get; set; }
        public string? PceBiosPath { get; set; }
        public string? GbaBiosPath { get; set; }
        public string? PsxBiosPath { get; set; }
        public string? NeoGeoBiosPath { get; set; }
        public string? PgmBiosPath { get; set; }
        public string? RenderBackendMode { get; set; }
        public Dictionary<string, string>? SnesSpecialRomPaths { get; set; }
        public Dictionary<string, string>? RomPsxSbiPaths { get; set; }
        public bool PsxAnalogControllerEnabled { get; set; }
        public bool PsxFastLoadEnabled { get; set; }
        public bool PsxSuperFastBootEnabled { get; set; }
        public string? PsxVideoStandardMode { get; set; }
        public int MasterVolumePercent { get; set; } = DefaultMasterVolumePercent;
        public bool MasterVolumeX2Override { get; set; }
        public int MachineRoomMusicVolumePercent { get; set; } = DefaultMachineRoomMusicVolumePercent;
        public int PsgMixPercent { get; set; } = DefaultPsgMixPercent;
        public int YmMixPercent { get; set; } = DefaultYmMixPercent;
        public int NoiseMixPercent { get; set; } = DefaultNoiseMixPercent;
        public bool AudioEnabled { get; set; } = true;
        public bool YmResampleLinear { get; set; } = false;
        public double Z80CyclesMult { get; set; } = 1.0;
        public bool SpeedLockEnabled { get; set; } = true;
        public bool RenderSkipEnabled { get; set; } = false;
        public double SpeedScale { get; set; } = 1.0;
        public bool SmsOverscanEnabled { get; set; } = false;
        public bool AllowDangerousSportTitles { get; set; } = false;
        public List<string>? SportTitleKeywords { get; set; }
        public bool SharpPixelsEnabled { get; set; } = true;
        public bool AdvancedPixelFilterEnabled { get; set; } = false;
        public bool CrtScanlinesEnabled { get; set; } = false;
        public int CrtScanlineStrengthPercent { get; set; } = DefaultCrtScanlineStrengthPercent;
        public bool CrtPowerIntroEnabled { get; set; } = true;
        public double MouseCaptureSensitivity { get; set; } = DefaultMouseCaptureSensitivity;
        public string? DefaultRegionOverride { get; set; }
        public Dictionary<string, string>? RomRegionOverrides { get; set; }
        public Dictionary<string, bool>? RomSegaCdRamCartOverrides { get; set; }
        public Dictionary<string, bool>? RomSegaCdLoadCdToRamOverrides { get; set; }
        public Dictionary<string, bool>? RomSegaCdForceNoDiscOverrides { get; set; }
        public string? FrameRateMode { get; set; }
        public bool UiEffectsEnabled { get; set; } = true;
        public bool BootDisintegrateEnabled { get; set; } = true;
        public double BootDisintegrateIntensity { get; set; } = 0.9;
        public double BootDisintegrateFragmentSize { get; set; } = 0.7;
        public string? RomStartEffect { get; set; } = "boot_disintegrate";
        public InputMappingSettingsToml? InputMappings { get; set; }
    }

    private sealed class InputMappingSettingsToml
    {
        public Dictionary<string, string>? KeyboardMappings { get; set; }
        public Dictionary<string, string>? GamepadMappings { get; set; }
        public Dictionary<string, string>? Gamepad2Mappings { get; set; }
        public Dictionary<string, string>? SnesKeyboardMappings { get; set; }
        public Dictionary<string, string>? SnesGamepadMappings { get; set; }
        public Dictionary<string, string>? SnesGamepad2Mappings { get; set; }
        public Dictionary<string, string>? PceKeyboardMappings { get; set; }
        public Dictionary<string, string>? PceGamepadMappings { get; set; }
        public Dictionary<string, string>? PceGamepad2Mappings { get; set; }
        public Dictionary<string, string>? PsxKeyboardMappings { get; set; }
        public Dictionary<string, string>? PsxGamepadMappings { get; set; }
        public Dictionary<string, string>? PsxGamepad2Mappings { get; set; }
        public Dictionary<string, string>? ArcadeKeyboardMappings { get; set; }
        public Dictionary<string, string>? ArcadeGamepadMappings { get; set; }
        public Dictionary<string, string>? ArcadeGamepad2Mappings { get; set; }
    }

    private sealed class TitleStatsEntry
    {
        public string Key { get; set; } = string.Empty;
        public string DisplayTitle { get; set; } = string.Empty;
        public int LaunchCount { get; set; }
        public double TotalPlaySeconds { get; set; }
        public DateTime? LastStartedUtc { get; set; }
        public DateTime? LastPlayedUtc { get; set; }
    }

    private sealed class TitleStatsFileToml
    {
        public List<TitleStatsEntryToml>? Titles { get; set; }
    }

    private sealed class TitleStatsEntryToml
    {
        public string? Key { get; set; }
        public string? DisplayTitle { get; set; }
        public int LaunchCount { get; set; }
        public double TotalPlaySeconds { get; set; }
        public string? LastStartedUtc { get; set; }
        public string? LastPlayedUtc { get; set; }
    }

    private enum SportShieldDecision
    {
        Cancel,
        Launch,
        TrustAndLaunch
    }

    private sealed class TrustedExceptionsToml
    {
        public List<string>? TrustedTitles { get; set; }
    }

    private void LoadSettings()
    {
        LoadTrustedSportExceptions();

        string path = GetSettingsPath();
        if (File.Exists(path))
        {
            try
            {
                var settings = TryLoadTomlSettings(path);
                if (settings != null)
                {
                    ApplySettings(settings);
                    return;
                }
            }
            catch
            {
                // Ignore settings parse errors and fall back to legacy files.
            }
        }

        bool migrated = TryMigrateJsonSettings();
        if (migrated)
            return;

        bool legacyMigrated = LoadLegacySettings();
        if (legacyMigrated)
            SaveSettings();
        else
            _romLibraryPath ??= ResolveDefaultRomLibraryPath();
    }

    private void ApplySettings(UiSettings settings)
    {
        _romLibraryPath = !string.IsNullOrWhiteSpace(settings.RomLibraryPath)
            ? settings.RomLibraryPath
            : ResolveDefaultRomLibraryPath();
        _romPickerSortIndex = NormalizeRomPickerSortIndex(settings.RomPickerSortIndex);
        _romPickerStarsFilterIndex = NormalizeRomPickerStarsFilterIndex(settings.RomPickerStarsFilterIndex);
        _machineRoomMp3FolderPath = !string.IsNullOrWhiteSpace(settings.MachineRoomMp3FolderPath)
            ? settings.MachineRoomMp3FolderPath
            : null;

        if (!string.IsNullOrWhiteSpace(settings.LastRomPath))
        {
            _romPath = settings.LastRomPath;
            if (RomPathText != null)
                RomPathText.Text = _romPath;
        }
        if (!string.IsNullOrWhiteSpace(settings.SelectedSkinPath))
        {
            try
            {
                SkinManager.Instance.LoadSkin(settings.SelectedSkinPath);
            }
            catch
            {
                // Ignore invalid or missing skin files and keep the active skin.
            }
        }
        if (!string.IsNullOrWhiteSpace(settings.PsxBiosPath))
        {
            _psxBiosPath = settings.PsxBiosPath;
            PsxAdapter.BiosPath = _psxBiosPath;
            if (PsxBiosPathText != null)
                PsxBiosPathText.Text = _psxBiosPath;
        }
        if (!string.IsNullOrWhiteSpace(settings.NeoGeoBiosPath))
        {
            _neoGeoBiosPath = settings.NeoGeoBiosPath;
            NeoGeoAdapter.BiosPath = _neoGeoBiosPath;
            if (NeoGeoBiosPathText != null)
                NeoGeoBiosPathText.Text = _neoGeoBiosPath;
        }
        if (!string.IsNullOrWhiteSpace(settings.PgmBiosPath))
        {
            _pgmBiosPath = settings.PgmBiosPath;
            McsArcadeAdapter.PgmBiosPath = _pgmBiosPath;
            if (PgmBiosPathText != null)
                PgmBiosPathText.Text = _pgmBiosPath;
        }
        if (!string.IsNullOrWhiteSpace(settings.GbaBiosPath))
        {
            _gbaBiosPath = settings.GbaBiosPath;
            GbaAdapter.BiosPath = _gbaBiosPath;
            if (GbaBiosPathText != null)
                GbaBiosPathText.Text = _gbaBiosPath;
        }
        _psxAnalogControllerEnabled = settings.PsxAnalogControllerEnabled;
        PsxAdapter.AnalogControllerEnabled = _psxAnalogControllerEnabled;
        if (PsxAnalogPadCheck != null)
            PsxAnalogPadCheck.IsChecked = _psxAnalogControllerEnabled;
        _renderBackendMode = RenderBackendConfig.TryGetEnvironmentOverride(out RenderBackendMode envRenderBackendMode)
            ? envRenderBackendMode
            : settings.RenderBackendMode;
        UpdateRenderBackendUi();
        _psxFastLoadEnabled = settings.PsxFastLoadEnabled;
        PsxAdapter.FastLoadEnabled = _psxFastLoadEnabled;
        if (PsxFastLoadCheck != null)
            PsxFastLoadCheck.IsChecked = _psxFastLoadEnabled;
        _psxSuperFastBootEnabled = settings.PsxSuperFastBootEnabled;
        PsxAdapter.SuperFastBootEnabled = _psxSuperFastBootEnabled;
        if (PsxSuperFastBootCheck != null)
            PsxSuperFastBootCheck.IsChecked = _psxSuperFastBootEnabled;
        _psxVideoStandardMode = settings.PsxVideoStandardMode;
        PsxAdapter.VideoStandardMode = _psxVideoStandardMode;
        UpdatePsxVideoStandardCombo();
        if (!string.IsNullOrWhiteSpace(settings.PceBiosPath))
        {
            _pceBiosPath = settings.PceBiosPath;
            PceCdAdapter.BiosPath = _pceBiosPath;
            if (PceBiosPathText != null)
                PceBiosPathText.Text = _pceBiosPath;
        }

        _snesSpecialRomPaths.Clear();
        if (settings.SnesSpecialRomPaths != null)
        {
            foreach (var entry in settings.SnesSpecialRomPaths)
            {
                if (!string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value))
                    _snesSpecialRomPaths[entry.Key] = entry.Value;
            }
        }
        ApplySnesSpecialRomOverrides();

        _recentRomPaths.Clear();
        if (settings.RecentRomPaths != null)
        {
            foreach (var path in settings.RecentRomPaths)
            {
                if (!string.IsNullOrWhiteSpace(path))
                    AddRecentRom(path, save: false, updateCombo: false);
            }
        }
        else if (!string.IsNullOrWhiteSpace(settings.LastRomPath))
        {
            AddRecentRom(settings.LastRomPath, save: false, updateCombo: false);
        }
        UpdateRecentRomCombo();

        _masterVolumePercent = ClampPercent(settings.MasterVolumePercent);
        _masterVolumeX2Override = settings.MasterVolumeX2Override;
        _machineRoomMusicVolumePercent = ClampPercent(settings.MachineRoomMusicVolumePercent);
        _psgMixPercent = ClampMixPercent(settings.PsgMixPercent);
        _ymMixPercent = ClampMixPercent(settings.YmMixPercent);
        _noiseMixPercent = ClampMixPercent(settings.NoiseMixPercent);
        _audioEnabled = settings.AudioEnabled;
        _ymResampleLinear = settings.YmResampleLinear;
        _z80CyclesMult = NormalizeZ80CyclesMult(settings.Z80CyclesMult > 0 ? settings.Z80CyclesMult : 1.0);
        _speedLockEnabled = settings.SpeedLockEnabled;
        _renderSkipEnabled = settings.RenderSkipEnabled;
        _speedScale = settings.SpeedScale > 0 ? settings.SpeedScale : 1.0;
        _smsOverscanEnabled = settings.SmsOverscanEnabled;
        _allowDangerousSportTitles = settings.AllowDangerousSportTitles;
        _sportTitleKeywords = NormalizeSportTitleKeywords(settings.SportTitleKeywords);
        _sharpPixelsEnabled = settings.SharpPixelsEnabled;
        _advancedPixelFilterEnabled = settings.AdvancedPixelFilterEnabled;
        _crtScanlinesEnabled = settings.CrtScanlinesEnabled;
        _crtScanlineStrengthPercent = ClampPercent(settings.CrtScanlineStrengthPercent);
        _crtPowerIntroEnabled = settings.CrtPowerIntroEnabled;
        _mouseCaptureSensitivity = NormalizeMouseCaptureSensitivity(settings.MouseCaptureSensitivity);
        _uiEffectsEnabled = settings.UiEffectsEnabled;
        _bootDisintegrateEnabled = settings.BootDisintegrateEnabled;
        _bootDisintegrateIntensity = Math.Clamp(settings.BootDisintegrateIntensity, 0.0, 1.0);
        _bootDisintegrateFragmentSize = Math.Clamp(settings.BootDisintegrateFragmentSize, 0.0, 1.0);
        _romStartEffect = string.IsNullOrWhiteSpace(settings.RomStartEffect)
            ? "boot_disintegrate"
            : settings.RomStartEffect;
        if (MouseCaptureSensitivitySlider != null)
            MouseCaptureSensitivitySlider.Value = _mouseCaptureSensitivity;
        UpdateMouseCaptureSensitivityText();
        ConfigureUiEffects();

        _defaultRegionOverride = settings.DefaultRegionOverride;
        _romRegionOverrides.Clear();
        if (settings.RomRegionOverrides != null)
        {
            foreach (var entry in settings.RomRegionOverrides)
                _romRegionOverrides[entry.Key] = entry.Value;
        }

        _romSegaCdRamCartOverrides.Clear();
        if (settings.RomSegaCdRamCartOverrides != null)
        {
            foreach (var entry in settings.RomSegaCdRamCartOverrides)
                _romSegaCdRamCartOverrides[entry.Key] = entry.Value;
        }

        _romSegaCdLoadCdToRamOverrides.Clear();
        if (settings.RomSegaCdLoadCdToRamOverrides != null)
        {
            foreach (var entry in settings.RomSegaCdLoadCdToRamOverrides)
                _romSegaCdLoadCdToRamOverrides[entry.Key] = entry.Value;
        }

        _romSegaCdForceNoDiscOverrides.Clear();
        if (settings.RomSegaCdForceNoDiscOverrides != null)
        {
            foreach (var entry in settings.RomSegaCdForceNoDiscOverrides)
                _romSegaCdForceNoDiscOverrides[entry.Key] = entry.Value;
        }

        _romPsxSbiPaths.Clear();
        if (settings.RomPsxSbiPaths != null)
        {
            foreach (var entry in settings.RomPsxSbiPaths)
            {
                if (!string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value))
                    _romPsxSbiPaths[entry.Key] = entry.Value;
            }
        }

        RegionOverride = _defaultRegionOverride;
        _frameRateMode = settings.FrameRateMode;
        PsxAdapter.FrameRateMode = _frameRateMode;
        UpdateFrameRateCombo();
        ApplyPsxSbiSelectionForRom(_romPath);

        // Input mappings
        if (settings.InputMappings != null)
        {
            _inputMappings = settings.InputMappings;
            NormalizeMappingSet(_inputMappings.MdSms, includePause: true);
            NormalizeMappingSet(_inputMappings.Snes, includePause: false);
            NormalizeMappingSet(_inputMappings.Pce, includePause: false);
            NormalizePsxMappingSet(_inputMappings.Psx);
            NormalizeArcadeMappingSet(_inputMappings.Arcade);
        }
        RefreshAutoFireUi();
        UpdateYmResampleUi();
        UpdateZ80CyclesMultUi();
        UpdateSpeedLockUi();
        UpdateRenderSkipUi();
        UpdateSpeedUi();
        UpdateDangerousSportTitlesUi();
        UpdateSharpPixelsUi();
        UpdateAdvancedPixelFilterUi();
        UpdateCrtScanlinesUi();
        UpdateCrtPowerIntroUi();
    }

    private static void NormalizeMappingSet(InputMappingSet set, bool includePause)
    {
        if (set.Gamepad2Mappings == null || set.Gamepad2Mappings.Count == 0)
            set.Gamepad2Mappings = new Dictionary<string, GamepadButton>();

        if (includePause)
        {
            if (!set.KeyboardMappings.ContainsKey("Pause"))
                set.KeyboardMappings["Pause"] = Key.Enter;
            if (!set.GamepadMappings.ContainsKey("Pause"))
                set.GamepadMappings["Pause"] = GamepadButton.Start;
            if (set.Gamepad2Mappings != null && !set.Gamepad2Mappings.ContainsKey("Pause"))
                set.Gamepad2Mappings["Pause"] = GamepadButton.Start;
        }

        set.KeyboardMappings.Remove("Reset");
        set.GamepadMappings.Remove("Reset");
        set.Gamepad2Mappings?.Remove("Reset");
    }

    private static void NormalizePsxMappingSet(InputMappingSet set)
    {
        NormalizeMappingSet(set, includePause: false);

        if (!set.KeyboardMappings.ContainsKey("L2"))
            set.KeyboardMappings["L2"] = Key.D1;
        if (!set.KeyboardMappings.ContainsKey("R2"))
            set.KeyboardMappings["R2"] = Key.D3;
        if (!set.GamepadMappings.ContainsKey("L2"))
            set.GamepadMappings["L2"] = GamepadButton.LeftTrigger;
        if (!set.GamepadMappings.ContainsKey("R2"))
            set.GamepadMappings["R2"] = GamepadButton.RightTrigger;
    }

    private static void NormalizeArcadeMappingSet(InputMappingSet set)
    {
        NormalizeMappingSet(set, includePause: false);

        if (!set.KeyboardMappings.ContainsKey("Up"))
            set.KeyboardMappings["Up"] = Key.Up;
        if (!set.KeyboardMappings.ContainsKey("Down"))
            set.KeyboardMappings["Down"] = Key.Down;
        if (!set.KeyboardMappings.ContainsKey("Left"))
            set.KeyboardMappings["Left"] = Key.Left;
        if (!set.KeyboardMappings.ContainsKey("Right"))
            set.KeyboardMappings["Right"] = Key.Right;
        if (!set.KeyboardMappings.ContainsKey("A"))
            set.KeyboardMappings["A"] = Key.Z;
        if (!set.KeyboardMappings.ContainsKey("B"))
            set.KeyboardMappings["B"] = Key.X;
        if (!set.KeyboardMappings.ContainsKey("C"))
            set.KeyboardMappings["C"] = Key.C;
        if (!set.KeyboardMappings.ContainsKey("X"))
            set.KeyboardMappings["X"] = Key.A;
        if (!set.KeyboardMappings.ContainsKey("Y"))
            set.KeyboardMappings["Y"] = Key.S;
        if (!set.KeyboardMappings.ContainsKey("Z"))
            set.KeyboardMappings["Z"] = Key.D;
        if (!set.KeyboardMappings.ContainsKey("Start"))
            set.KeyboardMappings["Start"] = Key.Enter;
        if (!set.KeyboardMappings.ContainsKey("Coin"))
            set.KeyboardMappings["Coin"] = Key.D5;

        if (!set.GamepadMappings.ContainsKey("Up"))
            set.GamepadMappings["Up"] = GamepadButton.DPadUp;
        if (!set.GamepadMappings.ContainsKey("Down"))
            set.GamepadMappings["Down"] = GamepadButton.DPadDown;
        if (!set.GamepadMappings.ContainsKey("Left"))
            set.GamepadMappings["Left"] = GamepadButton.DPadLeft;
        if (!set.GamepadMappings.ContainsKey("Right"))
            set.GamepadMappings["Right"] = GamepadButton.DPadRight;
        if (!set.GamepadMappings.ContainsKey("A"))
            set.GamepadMappings["A"] = GamepadButton.A;
        if (!set.GamepadMappings.ContainsKey("B"))
            set.GamepadMappings["B"] = GamepadButton.B;
        if (!set.GamepadMappings.ContainsKey("C"))
            set.GamepadMappings["C"] = GamepadButton.X;
        if (!set.GamepadMappings.ContainsKey("X"))
            set.GamepadMappings["X"] = GamepadButton.Y;
        if (!set.GamepadMappings.ContainsKey("Y"))
            set.GamepadMappings["Y"] = GamepadButton.LeftShoulder;
        if (!set.GamepadMappings.ContainsKey("Z"))
            set.GamepadMappings["Z"] = GamepadButton.RightShoulder;
        if (!set.GamepadMappings.ContainsKey("Start"))
            set.GamepadMappings["Start"] = GamepadButton.Start;
        if (!set.GamepadMappings.ContainsKey("Coin"))
            set.GamepadMappings["Coin"] = GamepadButton.Back;
    }

    private static int ClampPercent(int value)
    {
        if (value < 0) return 0;
        if (value > 100) return 100;
        return value;
    }

    private static int NormalizeRomPickerSortIndex(int value)
        => Math.Clamp(value, 0, 3);

    private static int NormalizeRomPickerStarsFilterIndex(int value)
        => Math.Clamp(value, 0, 5);

    private bool LoadLegacySettings()
    {
        bool loaded = false;
        if (File.Exists(GetLegacyLastRomPathSettingsPath()))
        {
            LoadLegacyLastRomPath();
            loaded = true;
        }

        if (File.Exists(GetLegacyRegionSettingsPath()))
        {
            LoadLegacyRegionOverrideSetting();
            loaded = true;
        }

        return loaded;
    }

    private void SaveSettings()
    {
        var settings = new UiSettings
        {
            LastRomPath = _romPath,
            SelectedSkinPath = string.IsNullOrWhiteSpace(SkinManager.Instance.CurrentSkin.SourcePath)
                ? null
                : SkinManager.Instance.CurrentSkin.SourcePath,
            RomLibraryPath = _romLibraryPath,
            RomPickerSortIndex = _romPickerSortIndex,
            RomPickerStarsFilterIndex = _romPickerStarsFilterIndex,
            MachineRoomMp3FolderPath = _machineRoomMp3FolderPath,
            RecentRomPaths = _recentRomPaths.ToList(),
            PceBiosPath = _pceBiosPath,
            GbaBiosPath = _gbaBiosPath,
            PsxBiosPath = _psxBiosPath,
            NeoGeoBiosPath = _neoGeoBiosPath,
            PgmBiosPath = _pgmBiosPath,
            RenderBackendMode = _renderBackendMode,
            SnesSpecialRomPaths = _snesSpecialRomPaths.Count > 0
                ? new Dictionary<string, string>(_snesSpecialRomPaths, StringComparer.OrdinalIgnoreCase)
                : null,
            RomPsxSbiPaths = _romPsxSbiPaths.Count > 0
                ? new Dictionary<string, string>(_romPsxSbiPaths, StringComparer.OrdinalIgnoreCase)
                : null,
            PsxAnalogControllerEnabled = _psxAnalogControllerEnabled,
            PsxFastLoadEnabled = _psxFastLoadEnabled,
            PsxSuperFastBootEnabled = _psxSuperFastBootEnabled,
            PsxVideoStandardMode = _psxVideoStandardMode,
            MasterVolumePercent = _masterVolumePercent,
            MasterVolumeX2Override = _masterVolumeX2Override,
            MachineRoomMusicVolumePercent = _machineRoomMusicVolumePercent,
            PsgMixPercent = _psgMixPercent,
            YmMixPercent = _ymMixPercent,
            NoiseMixPercent = _noiseMixPercent,
            AudioEnabled = _audioEnabled,
            YmResampleLinear = _ymResampleLinear,
            Z80CyclesMult = _z80CyclesMult,
            SpeedLockEnabled = _speedLockEnabled,
            RenderSkipEnabled = _renderSkipEnabled,
            SpeedScale = _speedScale,
            SmsOverscanEnabled = _smsOverscanEnabled,
            AllowDangerousSportTitles = _allowDangerousSportTitles,
            SportTitleKeywords = new List<string>(_sportTitleKeywords),
            SharpPixelsEnabled = _sharpPixelsEnabled,
            AdvancedPixelFilterEnabled = _advancedPixelFilterEnabled,
            CrtScanlinesEnabled = _crtScanlinesEnabled,
            CrtScanlineStrengthPercent = _crtScanlineStrengthPercent,
            CrtPowerIntroEnabled = _crtPowerIntroEnabled,
            MouseCaptureSensitivity = _mouseCaptureSensitivity,
            UiEffectsEnabled = _uiEffectsEnabled,
            BootDisintegrateEnabled = _bootDisintegrateEnabled,
            BootDisintegrateIntensity = _bootDisintegrateIntensity,
            BootDisintegrateFragmentSize = _bootDisintegrateFragmentSize,
            RomStartEffect = _romStartEffect,
            DefaultRegionOverride = _defaultRegionOverride,
            RomRegionOverrides = new Dictionary<string, ConsoleRegion>(_romRegionOverrides, StringComparer.OrdinalIgnoreCase),
            RomSegaCdRamCartOverrides = new Dictionary<string, bool>(_romSegaCdRamCartOverrides, StringComparer.OrdinalIgnoreCase),
            RomSegaCdLoadCdToRamOverrides = new Dictionary<string, bool>(_romSegaCdLoadCdToRamOverrides, StringComparer.OrdinalIgnoreCase),
            RomSegaCdForceNoDiscOverrides = new Dictionary<string, bool>(_romSegaCdForceNoDiscOverrides, StringComparer.OrdinalIgnoreCase),
            FrameRateMode = _frameRateMode,
            InputMappings = _inputMappings
        };
        WriteTomlSettings(GetSettingsPath(), settings);
    }

    private static string GetSettingsPath()
        => Path.Combine(Directory.GetCurrentDirectory(), SettingsFileName);

    private static string? ResolveDefaultRomLibraryPath()
    {
        string? mameRoms = NeoGeoAdapter.DefaultMameRomDirectory;
        return !string.IsNullOrWhiteSpace(mameRoms) && Directory.Exists(mameRoms)
            ? mameRoms
            : null;
    }

    private static string GetLegacyJsonSettingsPath()
        => Path.Combine(Directory.GetCurrentDirectory(), LegacyJsonSettingsFileName);

    private static string GetTrustedSportExceptionsPath()
        => Path.Combine(Directory.GetCurrentDirectory(), TrustedSportExceptionsFileName);

    private void LoadTrustedSportExceptions()
    {
        _trustedSportTitleExceptions.Clear();
        string path = GetTrustedSportExceptionsPath();
        if (!File.Exists(path))
            return;

        try
        {
            TrustedExceptionsToml? raw = Toml.ToModel<TrustedExceptionsToml>(File.ReadAllText(path));
            if (raw?.TrustedTitles == null)
                return;

            foreach (string title in raw.TrustedTitles)
            {
                string? normalized = NormalizeTrustedSportTitle(title);
                if (!string.IsNullOrWhiteSpace(normalized))
                    _trustedSportTitleExceptions.Add(normalized);
            }
        }
        catch
        {
        }
    }

    private void SaveTrustedSportExceptions()
    {
        try
        {
            var model = new TrustedExceptionsToml
            {
                TrustedTitles = _trustedSportTitleExceptions
                    .OrderBy(static title => title, StringComparer.OrdinalIgnoreCase)
                    .ToList()
            };
            File.WriteAllText(GetTrustedSportExceptionsPath(), Toml.FromModel(model));
        }
        catch
        {
        }
    }

    private static UiSettings? TryLoadTomlSettings(string path)
    {
        try
        {
            string toml = File.ReadAllText(path);
            var raw = Toml.ToModel<UiSettingsToml>(toml);
            return ConvertTomlToSettings(raw);
        }
        catch
        {
            return null;
        }
    }

    private bool TryMigrateJsonSettings()
    {
        string legacyPath = GetLegacyJsonSettingsPath();
        if (!File.Exists(legacyPath))
            return false;

        try
        {
            string json = File.ReadAllText(legacyPath);
            var settings = JsonSerializer.Deserialize<UiSettings>(json);
            if (settings == null)
                return false;

            ApplySettings(settings);
            WriteTomlSettings(GetSettingsPath(), settings);
            File.Move(legacyPath, legacyPath + ".bak", overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteTomlSettings(string path, UiSettings settings)
    {
        UiSettingsToml model = ConvertSettingsToToml(settings);
        string toml = Toml.FromModel(model);
        File.WriteAllText(path, toml);
    }

    private static UiSettingsToml ConvertSettingsToToml(UiSettings settings)
    {
        var model = new UiSettingsToml
        {
            LastRomPath = settings.LastRomPath,
            SelectedSkinPath = settings.SelectedSkinPath,
            RomLibraryPath = settings.RomLibraryPath,
            RomPickerSortIndex = NormalizeRomPickerSortIndex(settings.RomPickerSortIndex),
            RomPickerStarsFilterIndex = NormalizeRomPickerStarsFilterIndex(settings.RomPickerStarsFilterIndex),
            MachineRoomMp3FolderPath = settings.MachineRoomMp3FolderPath,
            RecentRomPaths = settings.RecentRomPaths,
            PceBiosPath = settings.PceBiosPath,
            GbaBiosPath = settings.GbaBiosPath,
            PsxBiosPath = settings.PsxBiosPath,
            NeoGeoBiosPath = settings.NeoGeoBiosPath,
            PgmBiosPath = settings.PgmBiosPath,
            RenderBackendMode = settings.RenderBackendMode.ToString(),
            SnesSpecialRomPaths = settings.SnesSpecialRomPaths,
            RomPsxSbiPaths = settings.RomPsxSbiPaths,
            PsxAnalogControllerEnabled = settings.PsxAnalogControllerEnabled,
            PsxFastLoadEnabled = settings.PsxFastLoadEnabled,
            PsxSuperFastBootEnabled = settings.PsxSuperFastBootEnabled,
            PsxVideoStandardMode = settings.PsxVideoStandardMode.ToString(),
            MasterVolumePercent = settings.MasterVolumePercent,
            MasterVolumeX2Override = settings.MasterVolumeX2Override,
            MachineRoomMusicVolumePercent = settings.MachineRoomMusicVolumePercent,
            PsgMixPercent = settings.PsgMixPercent,
            YmMixPercent = settings.YmMixPercent,
            NoiseMixPercent = settings.NoiseMixPercent,
            AudioEnabled = settings.AudioEnabled,
            YmResampleLinear = settings.YmResampleLinear,
            Z80CyclesMult = settings.Z80CyclesMult,
            SpeedLockEnabled = settings.SpeedLockEnabled,
            RenderSkipEnabled = settings.RenderSkipEnabled,
            SpeedScale = settings.SpeedScale,
            SmsOverscanEnabled = settings.SmsOverscanEnabled,
            UiEffectsEnabled = settings.UiEffectsEnabled,
            BootDisintegrateEnabled = settings.BootDisintegrateEnabled,
            BootDisintegrateIntensity = settings.BootDisintegrateIntensity,
            BootDisintegrateFragmentSize = settings.BootDisintegrateFragmentSize,
            RomStartEffect = settings.RomStartEffect,
            AllowDangerousSportTitles = settings.AllowDangerousSportTitles,
            SportTitleKeywords = settings.SportTitleKeywords,
            SharpPixelsEnabled = settings.SharpPixelsEnabled,
            AdvancedPixelFilterEnabled = settings.AdvancedPixelFilterEnabled,
            CrtScanlinesEnabled = settings.CrtScanlinesEnabled,
            CrtScanlineStrengthPercent = settings.CrtScanlineStrengthPercent,
            CrtPowerIntroEnabled = settings.CrtPowerIntroEnabled,
            MouseCaptureSensitivity = settings.MouseCaptureSensitivity,
            DefaultRegionOverride = settings.DefaultRegionOverride.ToString(),
            FrameRateMode = settings.FrameRateMode.ToString()
        };

        if (settings.RomRegionOverrides != null)
        {
            var table = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in settings.RomRegionOverrides)
                table[entry.Key] = entry.Value.ToString();
            if (table.Count > 0)
                model.RomRegionOverrides = table;
        }

        if (settings.SnesSpecialRomPaths != null && settings.SnesSpecialRomPaths.Count > 0)
            model.SnesSpecialRomPaths = new Dictionary<string, string>(settings.SnesSpecialRomPaths, StringComparer.OrdinalIgnoreCase);

        if (settings.RomPsxSbiPaths != null && settings.RomPsxSbiPaths.Count > 0)
            model.RomPsxSbiPaths = new Dictionary<string, string>(settings.RomPsxSbiPaths, StringComparer.OrdinalIgnoreCase);

        if (settings.RomSegaCdRamCartOverrides != null && settings.RomSegaCdRamCartOverrides.Count > 0)
            model.RomSegaCdRamCartOverrides = new Dictionary<string, bool>(settings.RomSegaCdRamCartOverrides, StringComparer.OrdinalIgnoreCase);

        if (settings.RomSegaCdLoadCdToRamOverrides != null && settings.RomSegaCdLoadCdToRamOverrides.Count > 0)
            model.RomSegaCdLoadCdToRamOverrides = new Dictionary<string, bool>(settings.RomSegaCdLoadCdToRamOverrides, StringComparer.OrdinalIgnoreCase);
        if (settings.RomSegaCdForceNoDiscOverrides != null && settings.RomSegaCdForceNoDiscOverrides.Count > 0)
            model.RomSegaCdForceNoDiscOverrides = new Dictionary<string, bool>(settings.RomSegaCdForceNoDiscOverrides, StringComparer.OrdinalIgnoreCase);

        if (settings.InputMappings != null)
        {
            model.InputMappings = new InputMappingSettingsToml
            {
                KeyboardMappings = ConvertKeyDict(settings.InputMappings.MdSms.KeyboardMappings),
                GamepadMappings = ConvertGamepadDict(settings.InputMappings.MdSms.GamepadMappings),
                Gamepad2Mappings = ConvertGamepadDict(settings.InputMappings.MdSms.Gamepad2Mappings),
                SnesKeyboardMappings = ConvertKeyDict(settings.InputMappings.Snes.KeyboardMappings),
                SnesGamepadMappings = ConvertGamepadDict(settings.InputMappings.Snes.GamepadMappings),
                SnesGamepad2Mappings = ConvertGamepadDict(settings.InputMappings.Snes.Gamepad2Mappings),
                PceKeyboardMappings = ConvertKeyDict(settings.InputMappings.Pce.KeyboardMappings),
                PceGamepadMappings = ConvertGamepadDict(settings.InputMappings.Pce.GamepadMappings),
                PceGamepad2Mappings = ConvertGamepadDict(settings.InputMappings.Pce.Gamepad2Mappings),
                PsxKeyboardMappings = ConvertKeyDict(settings.InputMappings.Psx.KeyboardMappings),
                PsxGamepadMappings = ConvertGamepadDict(settings.InputMappings.Psx.GamepadMappings),
                PsxGamepad2Mappings = ConvertGamepadDict(settings.InputMappings.Psx.Gamepad2Mappings),
                ArcadeKeyboardMappings = ConvertKeyDict(settings.InputMappings.Arcade.KeyboardMappings),
                ArcadeGamepadMappings = ConvertGamepadDict(settings.InputMappings.Arcade.GamepadMappings),
                ArcadeGamepad2Mappings = ConvertGamepadDict(settings.InputMappings.Arcade.Gamepad2Mappings)
            };
            if (model.InputMappings.KeyboardMappings == null
                && model.InputMappings.GamepadMappings == null
                && model.InputMappings.Gamepad2Mappings == null
                && model.InputMappings.SnesKeyboardMappings == null
                && model.InputMappings.SnesGamepadMappings == null
                && model.InputMappings.SnesGamepad2Mappings == null
                && model.InputMappings.PceKeyboardMappings == null
                && model.InputMappings.PceGamepadMappings == null
                && model.InputMappings.PceGamepad2Mappings == null
                && model.InputMappings.PsxKeyboardMappings == null
                && model.InputMappings.PsxGamepadMappings == null
                && model.InputMappings.PsxGamepad2Mappings == null
                && model.InputMappings.ArcadeKeyboardMappings == null
                && model.InputMappings.ArcadeGamepadMappings == null
                && model.InputMappings.ArcadeGamepad2Mappings == null)
            {
                model.InputMappings = null;
            }
        }

        return model;
    }

    private static UiSettings? ConvertTomlToSettings(UiSettingsToml? raw)
    {
        if (raw == null)
            return null;

        var settings = new UiSettings
        {
            LastRomPath = raw.LastRomPath,
            SelectedSkinPath = raw.SelectedSkinPath,
            RomLibraryPath = raw.RomLibraryPath,
            RomPickerSortIndex = NormalizeRomPickerSortIndex(raw.RomPickerSortIndex),
            RomPickerStarsFilterIndex = NormalizeRomPickerStarsFilterIndex(raw.RomPickerStarsFilterIndex),
            MachineRoomMp3FolderPath = raw.MachineRoomMp3FolderPath,
            RecentRomPaths = raw.RecentRomPaths,
            PceBiosPath = raw.PceBiosPath,
            GbaBiosPath = raw.GbaBiosPath,
            PsxBiosPath = raw.PsxBiosPath,
            NeoGeoBiosPath = raw.NeoGeoBiosPath,
            PgmBiosPath = raw.PgmBiosPath,
            RenderBackendMode = ParseRenderBackendMode(raw.RenderBackendMode),
            PsxAnalogControllerEnabled = raw.PsxAnalogControllerEnabled,
            PsxFastLoadEnabled = raw.PsxFastLoadEnabled,
            PsxSuperFastBootEnabled = raw.PsxSuperFastBootEnabled,
            MasterVolumePercent = raw.MasterVolumePercent,
            MasterVolumeX2Override = raw.MasterVolumeX2Override,
            MachineRoomMusicVolumePercent = raw.MachineRoomMusicVolumePercent,
            PsgMixPercent = raw.PsgMixPercent,
            YmMixPercent = raw.YmMixPercent,
            NoiseMixPercent = raw.NoiseMixPercent,
            AudioEnabled = raw.AudioEnabled,
            YmResampleLinear = raw.YmResampleLinear,
            Z80CyclesMult = raw.Z80CyclesMult,
            SpeedLockEnabled = raw.SpeedLockEnabled,
            RenderSkipEnabled = raw.RenderSkipEnabled,
            SpeedScale = raw.SpeedScale,
            SmsOverscanEnabled = raw.SmsOverscanEnabled,
            AllowDangerousSportTitles = raw.AllowDangerousSportTitles,
            SportTitleKeywords = raw.SportTitleKeywords,
            SharpPixelsEnabled = raw.SharpPixelsEnabled,
            AdvancedPixelFilterEnabled = raw.AdvancedPixelFilterEnabled,
            CrtScanlinesEnabled = raw.CrtScanlinesEnabled,
            CrtScanlineStrengthPercent = raw.CrtScanlineStrengthPercent,
            CrtPowerIntroEnabled = raw.CrtPowerIntroEnabled,
            MouseCaptureSensitivity = raw.MouseCaptureSensitivity,
            UiEffectsEnabled = raw.UiEffectsEnabled,
            BootDisintegrateEnabled = raw.BootDisintegrateEnabled,
            BootDisintegrateIntensity = raw.BootDisintegrateIntensity,
            BootDisintegrateFragmentSize = raw.BootDisintegrateFragmentSize,
            RomStartEffect = raw.RomStartEffect
        };

        if (Enum.TryParse<ConsoleRegion>(raw.DefaultRegionOverride ?? string.Empty, out var region))
            settings.DefaultRegionOverride = region;
        if (Enum.TryParse<FrameRateMode>(raw.FrameRateMode ?? string.Empty, out var frameRate))
            settings.FrameRateMode = frameRate;
        if (Enum.TryParse<PsxVideoStandardMode>(raw.PsxVideoStandardMode ?? string.Empty, out var psxVideoStandard))
            settings.PsxVideoStandardMode = psxVideoStandard;

        if (raw.SnesSpecialRomPaths != null)
        {
            settings.SnesSpecialRomPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in raw.SnesSpecialRomPaths)
            {
                if (!string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value))
                    settings.SnesSpecialRomPaths[entry.Key] = entry.Value;
            }
        }

        if (raw.RomPsxSbiPaths != null)
        {
            settings.RomPsxSbiPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in raw.RomPsxSbiPaths)
            {
                if (!string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value))
                    settings.RomPsxSbiPaths[entry.Key] = entry.Value;
            }
        }

        if (raw.RomRegionOverrides != null)
        {
            settings.RomRegionOverrides = new Dictionary<string, ConsoleRegion>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in raw.RomRegionOverrides)
            {
                if (Enum.TryParse<ConsoleRegion>(entry.Value ?? string.Empty, out var regionOverride))
                    settings.RomRegionOverrides[entry.Key] = regionOverride;
            }
        }

        if (raw.RomSegaCdRamCartOverrides != null)
        {
            settings.RomSegaCdRamCartOverrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in raw.RomSegaCdRamCartOverrides)
                settings.RomSegaCdRamCartOverrides[entry.Key] = entry.Value;
        }

        if (raw.RomSegaCdLoadCdToRamOverrides != null)
        {
            settings.RomSegaCdLoadCdToRamOverrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in raw.RomSegaCdLoadCdToRamOverrides)
                settings.RomSegaCdLoadCdToRamOverrides[entry.Key] = entry.Value;
        }
        if (raw.RomSegaCdForceNoDiscOverrides != null)
        {
            settings.RomSegaCdForceNoDiscOverrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in raw.RomSegaCdForceNoDiscOverrides)
                settings.RomSegaCdForceNoDiscOverrides[entry.Key] = entry.Value;
        }

        settings.InputMappings = ConvertTomlInputMappings(raw.InputMappings) ?? settings.InputMappings;
        return settings;
    }

    private static List<string> NormalizeSportTitleKeywords(List<string>? raw)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> source = raw is { Count: > 0 } ? raw : s_defaultSportTitleKeywords;
        foreach (string entry in source)
        {
            string value = entry?.Trim() ?? string.Empty;
            if (value.Length == 0 || !seen.Add(value))
                continue;
            result.Add(value);
        }

        return result;
    }

    private sealed record SnesSpecialRomDefinition(
        string Key,
        string DisplayName,
        string EnvironmentVariable,
        string? Note = null);

    private static InputMappingSettings? ConvertTomlInputMappings(InputMappingSettingsToml? raw)
    {
        if (raw == null)
            return null;

        var mappings = new InputMappingSettings();
        bool any = false;

        any |= ApplyTomlMappings(raw.KeyboardMappings, mappings.MdSms.KeyboardMappings);
        any |= ApplyTomlMappings(raw.GamepadMappings, mappings.MdSms.GamepadMappings);
        any |= ApplyTomlMappings(raw.Gamepad2Mappings, mappings.MdSms.Gamepad2Mappings);

        any |= ApplyTomlMappings(raw.SnesKeyboardMappings, mappings.Snes.KeyboardMappings);
        any |= ApplyTomlMappings(raw.SnesGamepadMappings, mappings.Snes.GamepadMappings);
        any |= ApplyTomlMappings(raw.SnesGamepad2Mappings, mappings.Snes.Gamepad2Mappings);

        any |= ApplyTomlMappings(raw.PceKeyboardMappings, mappings.Pce.KeyboardMappings);
        any |= ApplyTomlMappings(raw.PceGamepadMappings, mappings.Pce.GamepadMappings);
        any |= ApplyTomlMappings(raw.PceGamepad2Mappings, mappings.Pce.Gamepad2Mappings);

        any |= ApplyTomlMappings(raw.PsxKeyboardMappings, mappings.Psx.KeyboardMappings);
        any |= ApplyTomlMappings(raw.PsxGamepadMappings, mappings.Psx.GamepadMappings);
        any |= ApplyTomlMappings(raw.PsxGamepad2Mappings, mappings.Psx.Gamepad2Mappings);

        any |= ApplyTomlMappings(raw.ArcadeKeyboardMappings, mappings.Arcade.KeyboardMappings);
        any |= ApplyTomlMappings(raw.ArcadeGamepadMappings, mappings.Arcade.GamepadMappings);
        any |= ApplyTomlMappings(raw.ArcadeGamepad2Mappings, mappings.Arcade.Gamepad2Mappings);

        return any ? mappings : null;
    }

    private static RenderBackendMode GetDefaultRenderBackendMode()
        => RenderBackendConfig.ResolvePreferredMode();

    private static RenderBackendMode ParseRenderBackendMode(string? raw)
        => RenderBackendConfig.Parse(raw);

    private static bool ApplyTomlMappings(Dictionary<string, string>? raw, Dictionary<string, Key> target)
    {
        bool any = false;
        if (raw == null)
            return false;
        foreach (var entry in raw)
        {
            if (Enum.TryParse<Key>(entry.Value ?? string.Empty, out var key))
            {
                target[entry.Key] = key;
                any = true;
            }
        }
        return any;
    }

    private static bool ApplyTomlMappings(Dictionary<string, string>? raw, Dictionary<string, GamepadButton> target)
    {
        bool any = false;
        if (raw == null)
            return false;
        foreach (var entry in raw)
        {
            if (Enum.TryParse<GamepadButton>(entry.Value ?? string.Empty, out var button))
            {
                target[entry.Key] = button;
                any = true;
            }
        }
        return any;
    }

    private static Dictionary<string, string>? ConvertKeyDict(Dictionary<string, Key> source)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in source)
            result[entry.Key] = entry.Value.ToString();
        return result.Count > 0 ? result : null;
    }

    private static Dictionary<string, string>? ConvertGamepadDict(Dictionary<string, GamepadButton> source)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in source)
            result[entry.Key] = entry.Value.ToString();
        return result.Count > 0 ? result : null;
    }

    private void LoadLegacyRegionOverrideSetting()
    {
        string path = GetLegacyRegionSettingsPath();
        if (!File.Exists(path))
            return;

        _romRegionOverrides.Clear();
        _defaultRegionOverride = ConsoleRegion.Auto;

        foreach (string rawLine in File.ReadAllLines(path))
        {
            string raw = rawLine.Trim();
            if (raw.Length == 0 || raw.StartsWith("#", StringComparison.Ordinal))
                continue;

            int equals = raw.IndexOf('=');
            if (equals < 0)
            {
                if (Enum.TryParse(raw, ignoreCase: true, out ConsoleRegion region))
                    _defaultRegionOverride = region;
                continue;
            }

            string key = raw[..equals].Trim();
            string value = raw[(equals + 1)..].Trim();
            if (!Enum.TryParse(value, ignoreCase: true, out ConsoleRegion parsed))
                continue;

            if (key.Equals("default", StringComparison.OrdinalIgnoreCase))
            {
                _defaultRegionOverride = parsed;
                continue;
            }

            if (key.StartsWith("serial:", StringComparison.OrdinalIgnoreCase))
                _romRegionOverrides[key] = parsed;
        }

        RegionOverride = _defaultRegionOverride;
    }

    private static string GetLegacyRegionSettingsPath()
        => Path.Combine(Directory.GetCurrentDirectory(), LegacyRegionSettingsFileName);

    private void LoadLegacyLastRomPath()
    {
        string path = GetLegacyLastRomPathSettingsPath();
        if (!File.Exists(path))
            return;

        string raw = File.ReadAllText(path).Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return;

        _romPath = raw;
        if (RomPathText != null)
            RomPathText.Text = _romPath;
        ApplyPsxSbiSelectionForRom(_romPath);
    }

    private static string GetLegacyLastRomPathSettingsPath()
        => Path.Combine(Directory.GetCurrentDirectory(), LegacyLastRomPathFileName);

    private async void OnStop(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        Interlocked.Increment(ref _startGeneration);
        Interlocked.Exchange(ref _coinPulseFrames, 0);
        DeactivateMouseCapture(updateStatus: false);
        _timer.Stop();
        EndTrackedPlaySession();
        StopEmuLoop();
        StatusText.Text = "Stopped";
        StopAudioEngine();
        _audioOutput?.Dispose();
        _audioOutput = null;
        if (SplashImage != null)
            SplashImage.IsVisible = true;
        StopHeartbeat();
        ResetPresentationState(clearBitmap: true);
        StopCrtPowerIntro(revealContent: false, showSplash: true);
        DisposeCurrentCore();
        _toneTestRunning = false;
        _psgBlipRunning = false;
        await _ambientMusicController.SetRomActiveAsync(false);
    }

    private void DisposeCurrentCore()
    {
        try
        {
            if (_core is IDisposable disposableCore)
                disposableCore.Dispose();
        }
        catch (Exception ex)
        {
            LogException(ex, "DisposeCurrentCore");
        }
        finally
        {
            _core = null;
        }
    }

    private void BeginTrackedPlaySession(string? romPath)
    {
        if (string.IsNullOrWhiteSpace(romPath))
            return;

        string? key = GetTitleStatsKey(romPath);
        if (string.IsNullOrWhiteSpace(key))
            return;

        TitleStatsEntry entry = GetOrCreateTitleStatsEntry(romPath, key);
        entry.LaunchCount++;
        entry.LastStartedUtc = DateTime.UtcNow;
        entry.DisplayTitle = GetTitleStatsDisplayTitle(romPath);
        _activeTitleStatsKey = key;
        _activeTitleStatsStartedUtc = entry.LastStartedUtc.Value;
        SaveTitleStats();
        Dispatcher.UIThread.Post(UpdateRecentRomCombo, DispatcherPriority.Background);
    }

    private void EndTrackedPlaySession()
    {
        if (string.IsNullOrWhiteSpace(_activeTitleStatsKey))
            return;

        if (_titleStats.TryGetValue(_activeTitleStatsKey, out TitleStatsEntry? entry))
        {
            DateTime nowUtc = DateTime.UtcNow;
            double elapsedSeconds = Math.Max(0, (nowUtc - _activeTitleStatsStartedUtc).TotalSeconds);
            entry.TotalPlaySeconds += elapsedSeconds;
            entry.LastPlayedUtc = nowUtc;
            SaveTitleStats();
        }

        _activeTitleStatsKey = null;
        Dispatcher.UIThread.Post(UpdateRecentRomCombo, DispatcherPriority.Background);
    }

    private void LoadTitleStats()
    {
        _titleStats.Clear();
        TitleStatsFileToml? raw = TryLoadTitleStats(GetTitleStatsPath());
        if (raw?.Titles == null)
            return;

        foreach (TitleStatsEntryToml item in raw.Titles)
        {
            if (string.IsNullOrWhiteSpace(item.Key))
                continue;

            string key = item.Key.Trim();
            _titleStats[key] = new TitleStatsEntry
            {
                Key = key,
                DisplayTitle = string.IsNullOrWhiteSpace(item.DisplayTitle) ? key : item.DisplayTitle.Trim(),
                LaunchCount = Math.Max(0, item.LaunchCount),
                TotalPlaySeconds = Math.Max(0, item.TotalPlaySeconds),
                LastStartedUtc = ParseUtcTimestamp(item.LastStartedUtc),
                LastPlayedUtc = ParseUtcTimestamp(item.LastPlayedUtc)
            };
        }
    }

    private static TitleStatsFileToml? TryLoadTitleStats(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            return Toml.ToModel<TitleStatsFileToml>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private void SaveTitleStats()
    {
        var model = new TitleStatsFileToml
        {
            Titles = _titleStats.Values
                .OrderByDescending(static entry => entry.TotalPlaySeconds)
                .ThenByDescending(static entry => entry.LaunchCount)
                .ThenBy(static entry => entry.DisplayTitle, StringComparer.OrdinalIgnoreCase)
                .Select(static entry => new TitleStatsEntryToml
                {
                    Key = entry.Key,
                    DisplayTitle = entry.DisplayTitle,
                    LaunchCount = entry.LaunchCount,
                    TotalPlaySeconds = Math.Round(entry.TotalPlaySeconds, 1),
                    LastStartedUtc = FormatUtcTimestamp(entry.LastStartedUtc),
                    LastPlayedUtc = FormatUtcTimestamp(entry.LastPlayedUtc)
                })
                .ToList()
        };

        File.WriteAllText(GetTitleStatsPath(), Toml.FromModel(model));
    }

    private static string GetTitleStatsPath()
        => Path.Combine(Directory.GetCurrentDirectory(), TitleStatsFileName);

    private TitleStatsEntry GetOrCreateTitleStatsEntry(string romPath, string key)
    {
        if (_titleStats.TryGetValue(key, out TitleStatsEntry? existing))
            return existing;

        var entry = new TitleStatsEntry
        {
            Key = key,
            DisplayTitle = GetTitleStatsDisplayTitle(romPath)
        };
        _titleStats[key] = entry;
        return entry;
    }

    private static string? GetTitleStatsKey(string? romPath)
    {
        if (string.IsNullOrWhiteSpace(romPath))
            return null;

        string normalized = NormalizeTitleForStats(Path.GetFileNameWithoutExtension(romPath) ?? romPath);
        return normalized.Length == 0 ? null : normalized.ToLowerInvariant();
    }

    private static string GetTitleStatsDisplayTitle(string romPath)
    {
        string normalized = NormalizeTitleForStats(Path.GetFileNameWithoutExtension(romPath) ?? romPath);
        return normalized.Length == 0 ? Path.GetFileNameWithoutExtension(romPath) ?? romPath : normalized;
    }

    private static string NormalizeTitleForStats(string rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
            return string.Empty;

        var sb = new StringBuilder(rawTitle.Length);
        int parenDepth = 0;
        int bracketDepth = 0;
        foreach (char ch in rawTitle)
        {
            if (ch == '(')
            {
                parenDepth++;
                continue;
            }

            if (ch == ')')
            {
                if (parenDepth > 0)
                    parenDepth--;
                continue;
            }

            if (ch == '[')
            {
                bracketDepth++;
                continue;
            }

            if (ch == ']')
            {
                if (bracketDepth > 0)
                    bracketDepth--;
                continue;
            }

            if (parenDepth > 0 || bracketDepth > 0)
                continue;

            char normalized = ch is '_' or '-' or '.' ? ' ' : ch;
            sb.Append(normalized);
        }

        string collapsed = string.Join(' ', sb.ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return collapsed.Trim();
    }

    private static string? FormatUtcTimestamp(DateTime? value)
        => value?.ToString("O");

    private static DateTime? ParseUtcTimestamp(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        if (DateTimeOffset.TryParse(
            value,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind,
            out DateTimeOffset roundtripParsed))
        {
            return roundtripParsed.UtcDateTime;
        }

        return DateTime.TryParse(
            value,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out DateTime legacyParsed)
            ? legacyParsed
            : null;
    }

    private void OnTestInterlace2(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_core is MdTracerAdapter adapter)
        {
            adapter.RunInterlaceMode2Test();
            StatusText.Text = "Interlace mode 2 test run - check console output";
        }
        else
        {
            StatusText.Text = "No tracing core available";
        }
    }

    private void OnToneTestClick(object? sender, RoutedEventArgs e)
    {
        _ = RunToneTestAsync();
    }

    private async void OnShowControls(object? sender, RoutedEventArgs e)
    {
        var root = new StackPanel { Spacing = 12, Margin = new Thickness(16) };
        root.Children.Add(new TextBlock
        {
            Text = "Controls",
            FontSize = 18,
            FontWeight = Avalonia.Media.FontWeight.Bold
        });

        root.Children.Add(BuildControlsSection("Gameplay",
            "Arrow keys: D-pad",
            "Z/X/C: A/B/C",
            "Enter: Start",
            "Right Shift: Mode / Select",
            "A/S/D: extra buttons in 6-button mode"));

        root.Children.Add(BuildControlsSection("Savestates",
            "F5: Save Slot 1",
            "F6: Save Slot 2",
            "F7: Save Slot 3",
            "F8: Load Slot 1",
            "F9: Debug snapshot",
            "F10: Load Slot 3"));

        root.Children.Add(BuildControlsSection("UI",
            "F1: Fullscreen",
            "Ctrl+F9: SMS VRAM/NT dump",
            "Snapshot includes screen + RAM + VRAM/CRAM/VSRAM"));

        root.Children.Add(BuildControlsSection("PSX Mouse Capture",
            "Machine Room > Mouse capture: arm host mouse control for PSX",
            "Sensitivity slider: controls how much pad movement each mouse move generates",
            "Move over the game screen: capture mouse input",
            "Mouse move: adds PSX D-pad input while captured",
            "Left/Right mouse: Cross/Circle while captured",
            "Esc: release mouse back to desktop"));

        var dialog = new Window
        {
            Title = "Controls",
            Width = ScaleDialogSize(420, _uiScale),
            Height = ScaleDialogSize(460, _uiScale),
            Background = new SolidColorBrush(Color.Parse("#0F1216")),
            Content = WrapDialogForUiScale(new ScrollViewer
            {
                Content = root
            }, _uiScale),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        await dialog.ShowDialog(this);
    }

    private async void OnInputSettings(object? sender, RoutedEventArgs e)
    {
        // Create and show input mapping configuration dialog
        Func<GamepadButton?>? gamepadProvider1 = _sdlInputInitialized
            ? () =>
            {
                UpdateGamepadState();
                return TryConsumeLastGamepad1ButtonPressed();
            }
            : null;
        Func<GamepadButton?>? gamepadProvider2 = _sdlInputInitialized && _activeGamepad2 != IntPtr.Zero
            ? () =>
            {
                UpdateGamepadState();
                return TryConsumeLastGamepad2ButtonPressed();
            }
            : null;
        var dialog = new InputMappingDialog(_inputMappings, _uiScale, gamepadProvider1, gamepadProvider2);
        if (await dialog.ShowDialog<bool>(this))
        {
            // Save updated mappings
            _inputMappings = dialog.Mappings;
            SaveSettings();
            RefreshAutoFireUi();
        }
    }

    private async void OnSkinSettings(object? sender, RoutedEventArgs e)
    {
        var dialog = new EutherDrive.UI.Skins.SkinPickerDialog();
        var selectedSkin = await dialog.ShowDialog<ApaSkin?>(this);
        if (selectedSkin != null)
            SaveSettings();
    }

    private void OnTateClicked(object? sender, RoutedEventArgs e)
    {
        _tateRotation = _tateRotation switch
        {
            TateRotation.Off => TateRotation.Clockwise,
            TateRotation.Clockwise => TateRotation.CounterClockwise,
            _ => TateRotation.Off
        };

        UpdateTateButton();
        _lastCoreFrameId = -1;
        if (_core != null)
            RenderFrame(_core);
        else
            UpdatePresentationLayout();
    }

    private void UpdateTateButton()
    {
        if (TateButton == null)
            return;

        TateButton.Content = _tateRotation switch
        {
            TateRotation.Clockwise => "TATE 90",
            TateRotation.CounterClockwise => "TATE 270",
            _ => "TATE"
        };
        ToolTip.SetTip(TateButton, _tateRotation switch
        {
            TateRotation.Clockwise => "Rotera bilden 90 grader medurs",
            TateRotation.CounterClockwise => "Rotera bilden 90 grader moturs",
            _ => "TATE-rotation av"
        });

        if (_tateRotation == TateRotation.Off)
            TateButton.Classes.Remove("action");
        else if (!TateButton.Classes.Contains("action"))
            TateButton.Classes.Add("action");
    }

    private static Control BuildControlsSection(string title, params string[] lines)
    {
        var section = new StackPanel { Spacing = 6 };
        section.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = Avalonia.Media.FontWeight.Bold
        });

        foreach (string line in lines)
        {
            section.Children.Add(new TextBlock
            {
                Text = line,
                FontSize = 12
            });
        }

        return section;
    }

    private void OnPsgBlipClick(object? sender, RoutedEventArgs e)
    {
        _ = RunPsgBlipAsync();
    }

    private async Task RunToneTestAsync()
    {
        if (_toneTestRunning)
            return;

        _toneTestRunning = true;
        StatusText.Text = "Tone test: playing 440 Hz...";
        Console.WriteLine("[TestToneGenerator] starting tone test.");

        try
        {
            using var sink = CreateAudioSink(AudioSinkEnv);
            sink.Start(48000, 2);
            var tone = TestToneGenerator.GenerateSine(48000, 440, 2.0, 2);
            sink.Submit(tone);
            await Task.Delay(TimeSpan.FromSeconds(2));
            sink.Stop();
            StatusText.Text = "Tone test: completed.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Tone test failed: {ex.Message}";
            Console.WriteLine($"[TestToneGenerator] error: {ex}");
        }
        finally
        {
            _toneTestRunning = false;
        }
    }

    private async Task RunPsgBlipAsync()
    {
        if (_psgBlipRunning)
            return;

        _psgBlipRunning = true;
        try
        {
            if (_core is not MdTracerAdapter adapter)
            {
                StatusText.Text = "PSG blip: core not ready";
                return;
            }

            StatusText.Text = "PSG blip: playing...";

            const int tone = 0x100;
            byte low = (byte)(tone & 0x0F);
            byte high = (byte)((tone >> 4) & 0x3F);

            if (!adapter.WritePsg((byte)(0x80 | low)))
            {
                StatusText.Text = "PSG blip: bus unavailable";
                return;
            }

            adapter.WritePsg(high);
            adapter.WritePsg(0x90);
            await Task.Delay(150);
            adapter.WritePsg(0x9F);

            StatusText.Text = "PSG blip: done";
        }
        finally
        {
            _psgBlipRunning = false;
        }
    }

    private void StartAudioEngineIfEnabled()
    {
        StopAudioEngine();
        _audioEnabled = AudioEnabledCheck?.IsChecked == true || AudioEnvEnabled;
        _audioTimedEnabled = _audioEnabled && AudioTimedEnvEnabled && !AudioRawTiming;
        ApplyAudioOptionsToCore();
        if (!_audioEnabled)
        {
            ResetAudioTiming();
            return;
        }

        _audioEngineSink = CreateAudioSink(AudioSinkEnv);
        _audioEngine = new AudioEngine(_audioEngineSink, AudioSampleRate, AudioChannels, framesPerBatch: AudioEngineBatchFrames, bufferFrames: AudioEngineBufferFrames);
        _audioEngine.SetTargetBufferedFrames(AudioTargetBufferedFrames);
        PrefillAudioEngineWithSilence();
        _audioEngine.Start();
        if (AudioPullEnabled)
        {
            _audioPullMode = true;
            _audioPullReady = false;
            _audioEngine.EnablePullMode(AudioPullProducer, targetBufferedFrames: AudioTargetBufferedFrames, maxFramesPerPull: AudioPullMaxFrames);
            if (_core is MdTracerAdapter)
                PrimePullAudio();
            else
                _audioPullReady = true;
        }
        else
        {
            _audioPullMode = false;
            _audioPullReady = false;
        }
        _audioFormatMismatchLogged = false;
        ResetAudioTiming();
        SeedAudioTimingFromCore();
        InitSnesAudioRing();
    }

    private static IAudioSink CreateAudioSink(string? sinkPrefRaw)
    {
        string? sinkPref = sinkPrefRaw?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(sinkPref) || sinkPref == "sdl2")
        {
            IAudioSink? sdlSink = Sdl2AudioSink.TryCreate();
            if (sdlSink != null)
                return sdlSink;

            IAudioSink? openAlSink = OpenAlAudioOutput.TryCreate();
            if (openAlSink != null)
                return openAlSink;

            return CreatePlatformFallbackAudioSink();
        }

        if (sinkPref == "openal")
        {
            IAudioSink? openAlSink = OpenAlAudioOutput.TryCreate();
            return openAlSink ?? CreatePlatformFallbackAudioSink();
        }

        if (sinkPref == "pwcat")
            return CreatePwCatOrFallbackAudioSink();

        return CreatePlatformFallbackAudioSink();
    }

    private static IAudioSink CreatePlatformFallbackAudioSink()
    {
        if (OperatingSystem.IsLinux())
            return new PwCatAudioSink();

        Console.WriteLine("[Audio] No native audio sink available for this platform; falling back to NullAudioSink.");
        return new NullAudioSink();
    }

    private static IAudioSink CreatePwCatOrFallbackAudioSink()
    {
        if (OperatingSystem.IsLinux())
            return new PwCatAudioSink();

        Console.WriteLine("[Audio] pw-cat requested on a non-Linux platform; falling back to NullAudioSink.");
        return new NullAudioSink();
    }

    private void StopAudioEngine()
    {
        if (_audioEngine == null)
            return;

        _audioEngine.Stop();
        _audioEngine = null;
        _audioEngineSink?.Dispose();
        _audioEngineSink = null;
        _snesAudioFillEnabled = true;
        ResetSnesAudioRing();
        _audioPullMode = false;
        _audioPullReady = false;
        ResetAudioTiming();
    }

    private void ProducePsgForFrame()
    {
        if (_audioEngine == null || _core == null)
            return;
        // Audio is filled in the emu loop when the ring buffer is low.
    }

    private void ResetAudioTiming()
    {
        _audioLastTicks = 0;
        _audioFrameAccumulator = 0;
        _audioDrivenAccumulator = 0;
        _audioLastDropLogTicks = 0;
        _audioLastSystemCycles = 0;
        _audioPullBufferedSamples = 0;
        _audioPullReady = false;
        _audioPullLastFrameCounter = -1;
        _audioPullLastFrameCounterTicks = 0;
    }

    private void SeedAudioTimingFromCore()
    {
        if (_core is not MdTracerAdapter adapter)
            return;

        // Make first post-load frame produce audio deterministically.
        long currentCycles = adapter.GetSystemCycles();
        if (currentCycles <= 0)
            return;

        if (!AudioClockFrame && !_audioPullMode && !_audioTimedEnabled)
        {
            double cps = adapter.GetM68kClockHz();
            double fps = adapter.GetTargetFps();
            if (cps > 0 && fps > 0)
            {
                long oneFrameCycles = (long)Math.Round(cps / fps);
                if (oneFrameCycles > 0)
                    _audioLastSystemCycles = Math.Max(0, currentCycles - oneFrameCycles);
                else
                    _audioLastSystemCycles = currentCycles;
            }
            else
            {
                _audioLastSystemCycles = currentCycles;
            }
        }
        else
        {
            _audioLastSystemCycles = currentCycles;
        }

        _audioLastTicks = Stopwatch.GetTimestamp();
    }

    private void InitSnesAudioRing()
    {
        int neededSamples = AudioEngineBufferFrames * AudioChannels;
        if (_snesAudioRing.Length != neededSamples)
            _snesAudioRing = new short[neededSamples];
        _snesAudioTemp = Array.Empty<short>();
        _snesAudioRead = 0;
        _snesAudioWrite = 0;
        _snesAudioCount = 0;
    }

    private void ResetSnesAudioRing()
    {
        lock (_snesAudioLock)
        {
            _snesAudioRead = 0;
            _snesAudioWrite = 0;
            _snesAudioCount = 0;
        }
    }

    private void EnqueueSnesAudio(ReadOnlySpan<short> audio)
    {
        if (audio.IsEmpty)
            return;
        lock (_snesAudioLock)
        {
            if (_snesAudioRing.Length == 0)
                InitSnesAudioRing();

            int available = _snesAudioRing.Length - _snesAudioCount;
            int toWrite = Math.Min(audio.Length, available);
            if (toWrite <= 0)
                return;

            int first = Math.Min(toWrite, _snesAudioRing.Length - _snesAudioWrite);
            audio.Slice(0, first).CopyTo(_snesAudioRing.AsSpan(_snesAudioWrite));
            _snesAudioWrite = (_snesAudioWrite + first) % _snesAudioRing.Length;
            int remaining = toWrite - first;
            if (remaining > 0)
            {
                audio.Slice(first, remaining).CopyTo(_snesAudioRing.AsSpan(0));
                _snesAudioWrite = remaining;
            }
            _snesAudioCount += toWrite;
        }
    }

    private ReadOnlySpan<short> DequeueSnesAudio(int frames)
    {
        if (frames <= 0)
            return ReadOnlySpan<short>.Empty;
        int neededSamples = frames * AudioChannels;
        lock (_snesAudioLock)
        {
            if (_snesAudioCount <= 0)
                return ReadOnlySpan<short>.Empty;

            int toRead = Math.Min(neededSamples, _snesAudioCount);
            if (_snesAudioTemp.Length < toRead)
                _snesAudioTemp = new short[toRead];

            int first = Math.Min(toRead, _snesAudioRing.Length - _snesAudioRead);
            _snesAudioRing.AsSpan(_snesAudioRead, first).CopyTo(_snesAudioTemp);
            _snesAudioRead = (_snesAudioRead + first) % _snesAudioRing.Length;
            int remaining = toRead - first;
            if (remaining > 0)
            {
                _snesAudioRing.AsSpan(0, remaining).CopyTo(_snesAudioTemp.AsSpan(first));
                _snesAudioRead = remaining;
            }
            _snesAudioCount -= toRead;
            return _snesAudioTemp.AsSpan(0, toRead);
        }
    }

    private void PrefillAudioEngineBuffer(MdTracerAdapter adapter)
    {
        if (_audioEngine == null)
            return;
        int target = AudioTargetBufferedFrames;
        if (target <= 0)
            return;
        int safety = 0;
        while (_audioEngine.BufferedFrames < target && safety < 128)
        {
            int need = target - _audioEngine.BufferedFrames;
            int chunk = need < AudioBufferChunkFrames ? need : AudioBufferChunkFrames;
            if (chunk <= 0)
                break;
            var audio = adapter.GetAudioBufferForFrames(chunk, out int rate, out int channels);
            if (audio.IsEmpty || rate != AudioSampleRate || channels != AudioChannels)
                break;
            _audioEngine.Submit(audio);
            safety++;
        }
    }

    private void PrefillAudioEngineWithSilence()
    {
        if (_audioEngine == null)
            return;
        int target = AudioTargetBufferedFrames;
        if (target <= 0)
            target = AudioEngineBatchFrames * 2;
        int chunkFrames = AudioEngineBatchFrames;
        int needed = Math.Min(target, AudioEngineBatchFrames * 2);
        if (needed <= 0)
            return;

        int samplesPerChunk = chunkFrames * AudioChannels;
        short[] silent = new short[samplesPerChunk];
        int remaining = needed;
        while (remaining > 0)
        {
            int frames = Math.Min(remaining, chunkFrames);
            int samples = frames * AudioChannels;
            _audioEngine.Submit(silent.AsSpan(0, samples));
            remaining -= frames;
        }
    }

    private void ApplyAudioOptionsToCore()
    {
        if (_core is not MdTracerAdapter adapter)
            return;

        bool uiAudioEnabled = AudioEnabledCheck?.IsChecked ?? true;
        bool wantYm = YmEnvEnabled || uiAudioEnabled;
        adapter.SetYmEnabled(wantYm);
        adapter.SetYmResampleLinear(_ymResampleLinear);
        double effectiveZ80Mult = NormalizeZ80CyclesMult(_z80CyclesMult);
        if (Math.Abs(effectiveZ80Mult - _z80CyclesMult) > 0.0001)
        {
            _z80CyclesMult = effectiveZ80Mult;
            UpdateZ80CyclesMultUi();
        }
        adapter.SetZ80CycleMultiplier(effectiveZ80Mult);
    }

    private void OnYmResampleChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (YmResampleCombo?.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            _ymResampleLinear = string.Equals(tag, "linear", StringComparison.OrdinalIgnoreCase);
            ApplyAudioOptionsToCore();
            SaveSettings();
        }
    }

    private void OnApplyZ80CyclesMult(object? sender, RoutedEventArgs e)
    {
        if (Z80CyclesMultTextBox == null)
            return;
        string raw = Z80CyclesMultTextBox.Text?.Trim() ?? string.Empty;
        if (!double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double value))
            return;
        if (value <= 0.0)
            return;
        _z80CyclesMult = NormalizeZ80CyclesMult(value);
        UpdateZ80CyclesMultUi();
        ApplyAudioOptionsToCore();
        SaveSettings();
    }

    private static double NormalizeZ80CyclesMult(double value)
    {
        if (!(value > 0.0) || double.IsNaN(value) || double.IsInfinity(value))
            return 1.0;
        if (AllowUnsafeZ80CyclesMult)
            return value;
        return 1.0;
    }

    private static double NormalizeMouseCaptureSensitivity(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return DefaultMouseCaptureSensitivity;

        return Math.Clamp(value, MinMouseCaptureSensitivity, MaxMouseCaptureSensitivity);
    }

    private void OnAudioToggle(object? sender, RoutedEventArgs e)
    {
        StartAudioEngineIfEnabled();
        _ambientMusicController.SetAudioEnabled(AudioEnabledCheck?.IsChecked == true || AudioEnvEnabled);
        MaybeUpdateDeckMonitorUi(force: true);
        SaveSettings();
    }

    private async void OnAmbientMusicClick(object? sender, RoutedEventArgs e)
    {
        _machineRoomMiniPlayerController.Stop();
        await _ambientMusicController.ToggleAsync();
        UpdateMachineRoomUi(_ambientMusicController.GetSnapshot(), _machineRoomMiniPlayerController.GetSnapshot());
    }

    private async void OnMachineRoomOpenClick(object? sender, RoutedEventArgs e)
    {
        var options = new FilePickerOpenOptions
        {
            Title = "Open Machine Room media or playlist",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Media and playlists")
                {
                    Patterns = new[]
                    {
                        "*.mp3", "*.mp4", "*.m4a", "*.aac", "*.flac", "*.ogg", "*.opus", "*.wav",
                        "*.webm", "*.mkv", "*.mov", "*.avi", "*.mpeg", "*.mpg", "*.wmv", "*.m3u", "*.m3u8", "*.pls"
                    }
                },
                FilePickerFileTypes.All
            }
        };

        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(options);
        if (files.Count == 0)
            return;

        string[] paths = files
            .Select(static file => file.TryGetLocalPath())
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(static path => path!)
            .ToArray();

        _machineRoomMiniPlayerController.LoadFiles(paths);
        AmbientMusicSnapshot ambient = _ambientMusicController.GetSnapshot();
        if (ambient.IsActive && !ambient.IsBusy)
            await _ambientMusicController.ToggleAsync();

        await _machineRoomMiniPlayerController.TogglePlayPauseAsync();
        UpdateMachineRoomUi(_ambientMusicController.GetSnapshot(), _machineRoomMiniPlayerController.GetSnapshot());
    }

    private async void OnMachineRoomPlayPauseClick(object? sender, RoutedEventArgs e)
    {
        AmbientMusicSnapshot ambient = _ambientMusicController.GetSnapshot();
        if (ambient.IsActive && !ambient.IsBusy)
            await _ambientMusicController.ToggleAsync();

        await _machineRoomMiniPlayerController.TogglePlayPauseAsync();
        UpdateMachineRoomUi(_ambientMusicController.GetSnapshot(), _machineRoomMiniPlayerController.GetSnapshot());
    }

    private async void OnMachineRoomPreviousClick(object? sender, RoutedEventArgs e)
    {
        await _machineRoomMiniPlayerController.PreviousAsync();
        UpdateMachineRoomUi(_ambientMusicController.GetSnapshot(), _machineRoomMiniPlayerController.GetSnapshot());
    }

    private async void OnMachineRoomNextClick(object? sender, RoutedEventArgs e)
    {
        await _machineRoomMiniPlayerController.NextAsync();
        UpdateMachineRoomUi(_ambientMusicController.GetSnapshot(), _machineRoomMiniPlayerController.GetSnapshot());
    }

    private async void OnMachineRoomRandomClick(object? sender, RoutedEventArgs e)
    {
        await _machineRoomMiniPlayerController.RandomFromDirectoryAsync(_machineRoomMp3FolderPath);
        UpdateMachineRoomUi(_ambientMusicController.GetSnapshot(), _machineRoomMiniPlayerController.GetSnapshot());
    }

    private async void OnMachineRoomMp3FolderClick(object? sender, RoutedEventArgs e)
    {
        IStorageFolder? startFolder = null;
        if (!string.IsNullOrWhiteSpace(_machineRoomMp3FolderPath) && Directory.Exists(_machineRoomMp3FolderPath))
            startFolder = await StorageProvider.TryGetFolderFromPathAsync(_machineRoomMp3FolderPath);

        var options = new FolderPickerOpenOptions
        {
            Title = "Select Machine Room media folder",
            AllowMultiple = false
        };
        if (startFolder != null)
            options.SuggestedStartLocation = startFolder;

        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(options);
        if (folders.Count == 0)
            return;

        string? folderPath = folders[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(folderPath))
            return;

        _machineRoomMp3FolderPath = folderPath;
        UpdateMachineRoomMp3FolderUi();
        UpdateMachineRoomUi(_ambientMusicController.GetSnapshot(), _machineRoomMiniPlayerController.GetSnapshot());
        SaveSettings();
    }

    private void OnMachineRoomMediaSwapClick(object? sender, RoutedEventArgs e)
    {
        MachineRoomMiniPlayerSnapshot miniPlayer = _machineRoomMiniPlayerController.GetSnapshot();
        if (!miniPlayer.HasSelection || !miniPlayer.IsVideo)
            return;

        _machineRoomMediaOnMainScreen = !_machineRoomMediaOnMainScreen;
        UpdateMachineRoomUi(_ambientMusicController.GetSnapshot(), miniPlayer);
    }

    private void OnMachineRoomStopClick(object? sender, RoutedEventArgs e)
    {
        _machineRoomMiniPlayerController.Stop();
        UpdateMachineRoomUi(_ambientMusicController.GetSnapshot(), _machineRoomMiniPlayerController.GetSnapshot());
    }

    private void OnMouseCaptureToggle(object? sender, RoutedEventArgs e)
    {
        _mouseCaptureEnabled = MouseCaptureCheck?.IsChecked == true;
        if (!_mouseCaptureEnabled)
            DeactivateMouseCapture(updateStatus: false);
    }

    private void OnMouseCaptureSensitivityChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        double sensitivity = NormalizeMouseCaptureSensitivity(e.NewValue);
        if (Math.Abs(sensitivity - _mouseCaptureSensitivity) < 0.001)
            return;

        _mouseCaptureSensitivity = sensitivity;
        UpdateMouseCaptureSensitivityText();
        SaveSettings();
    }

    private void UpdateMouseCaptureSensitivityText()
    {
        if (MouseCaptureSensitivityValueText != null)
            MouseCaptureSensitivityValueText.Text = $"{_mouseCaptureSensitivity:0.00}x";
    }

    private void OnInterlaceTestToggle(object? sender, RoutedEventArgs e)
    {
        bool enabled = InterlaceTestCheck?.IsChecked == true;

        if (InterlaceTestInfo != null)
        {
            if (enabled)
            {
                InterlaceTestInfo.Text = "Interlace Test Mode: 320x448 | Field toggles every frame | Scanlines every 16 lines";
                Console.WriteLine("[UI] Interlace Test Mode ENABLED - 320x448 framebuffer");
            }
            else
            {
                InterlaceTestInfo.Text = "";
            }
        }

        if (enabled)
        {
            // Enable test mode - stop any running core and start test core (no ROM needed)
            _timer.Stop();
            StopEmuLoop();
            _frames = 0;
            _fpsSw.Restart();

            _core = new InterlaceTestCore();
            _core.Reset();

            // Enable and sync static mode checkbox
            if (InterlaceStaticCheck != null)
            {
                InterlaceStaticCheck.IsEnabled = true;
                InterlaceStaticCheck.IsChecked = true; // Default to static for easier verification
            }

            EnsureBitmapFromCore();
            if (SplashImage != null)
                SplashImage.IsVisible = false;

            StartEmuLoop();
            _timer.Start();
            StatusText.Text = "Interlace Test Mode (320x448) - NO ROM";
            Focus();
        }
        else
        {
            // Disable test mode - stop test core
            _timer.Stop();
            StopEmuLoop();
            _core = null;

            // Disable static mode checkbox
            if (InterlaceStaticCheck != null)
            {
                InterlaceStaticCheck.IsEnabled = false;
                InterlaceStaticCheck.IsChecked = false;
            }

            // If a ROM was previously loaded, restart it
            if (!string.IsNullOrWhiteSpace(_romPath))
            {
                OnStart(null, null);
            }
            else if (SplashImage != null)
            {
                SplashImage.IsVisible = true;
            }
            StatusText.Text = "Stopped";
        }
    }

    private void OnInterlaceStaticToggle(object? sender, RoutedEventArgs e)
    {
        if (_core is InterlaceTestCore testCore)
        {
            testCore.StaticMode = InterlaceStaticCheck?.IsChecked == true;
            Console.WriteLine($"[UI] Interlace Static Mode: {testCore.StaticMode}");
        }
    }

    private void OnAsciiStreamToggle(object? sender, RoutedEventArgs e)
    {
        if (_core is MdTracerAdapter adapter)
        {
            bool enabled = AsciiStreamCheck?.IsChecked == true;
            adapter.SetAsciiStreamEnabled(enabled);
            Console.WriteLine($"[UI] ASCII Stream: {(enabled ? "ENABLED" : "DISABLED")}");
            StatusText.Text = enabled ? "ASCII Stream ON" : "ASCII Stream OFF";
        }
        else
        {
            Console.WriteLine("[UI] ASCII Stream: No MdTracerAdapter core");
            StatusText.Text = "ASCII Stream: N/A";
        }
    }

    private void OnPreserveFbToggle(object? sender, RoutedEventArgs e)
    {
        bool enabled = PreserveFbCheck?.IsChecked == true;
        md_vdp.PreserveFramebufferOnDisplayOff = enabled;
        Console.WriteLine($"[UI] Preserve FB on Display Off: {(enabled ? "ENABLED" : "DISABLED")}");
        StatusText.Text = enabled ? "Preserve FB ON" : "Preserve FB OFF";
    }

    private void Tick()
    {
        if (_core == null)
            return;
        try
        {
            bool postedFramePresent = ShouldUsePostedFramePresenter(_core);
            UpdateUiPresentTimerCadence();
            MaybeUpdateStatusText();
            long tickStart = TracePerf ? Stopwatch.GetTimestamp() : 0;

            if (_tickTraceEnabled && (++_tickTraceCount % 60) == 0)
                Console.WriteLine("[UI] Tick " + _tickTraceCount);

            // rendera frame
            var core = _core;
            if (!postedFramePresent && _renderSkipEnabled)
            {
                double emuFps = Volatile.Read(ref _emuActualFps);
                double targetFps = GetLiveTargetFps();
                if (emuFps > (targetFps * 1.02))
                {
                    _renderSkipCounter++;
                    if ((_renderSkipCounter & 1) == 1)
                        return;
                }
                else
                {
                    _renderSkipCounter = 0;
                }
            }
            if (!postedFramePresent && Dispatcher.UIThread.CheckAccess())
            {
                RenderFrame(core);
            }
            else if (!postedFramePresent)
            {
                QueuePresentFrameOnUi(core);
            }

            if (TracePerf)
                PerfHotspots.Add(PerfHotspot.UiTick, Stopwatch.GetTimestamp() - tickStart);

            // fps
            _frames++;
            if (_fpsSw.ElapsedMilliseconds >= 1000)
            {
                FpsText.Text = $"FPS: {_frames}";
                double emuFps = Volatile.Read(ref _emuActualFps);
                EmuFpsText.Text = $"Emu FPS: {emuFps:0.0}";
                _frames = 0;
                _fpsSw.Restart();
            }

            long? frame = _core != null ? TryGetCoreFrameCounter(_core) : null;
            FrameText.Text = $"Frame: {(frame.HasValue ? frame.Value.ToString() : "-")}";

            if (ResolutionText != null)
            {
                if (_lastPresentedWidth > 0 && _lastPresentedHeight > 0)
                    ResolutionText.Text = $"Resolution: {_lastPresentedWidth}x{_lastPresentedHeight}";
                else if (_core != null)
                {
                    _ = _core.GetFrameBuffer(out int w, out int h, out _);
                    ResolutionText.Text = w > 0 && h > 0 ? $"Resolution: {w}x{h}" : "Resolution: -";
                }
                else
                {
                    ResolutionText.Text = "Resolution: -";
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("[UI] Tick exception: " + ex);
            StatusText.Text = $"Tick failed: {ex.GetType().Name}: {ex.Message}";
            _timer.Stop();
            _emuRunning = false;
        }
    }

    private void MaybeUpdateStatusText()
    {
        if (_core == null)
            return;

        long now = _fpsSw.ElapsedMilliseconds;
        if (now - _lastStatusUpdateMs < 250)
            return;

        string keys;
        lock (_keysDown)
        {
            keys = _keysDown.Count == 0
                ? "-"
                : string.Join(", ", _keysDown.OrderBy(k => k.ToString()));
        }

        long frame = TryGetCoreFrameCounter(_core) ?? -1;

        if (keys == _lastStatusKeys && frame == _lastStatusFrame && now - _lastStatusUpdateMs < 1000)
            return;

        _lastStatusUpdateMs = now;
        _lastStatusKeys = keys;
        _lastStatusFrame = frame;
        string frameText = frame >= 0 ? frame.ToString() : "-";
        StatusText.Text = $"Core: {_core.GetType().Name}  Frame: {frameText}  Keys: {keys}";
    }

    private static long? TryGetCoreFrameCounter(IEmulatorCore core)
    {
        if (core is EutherDrive.Core.Savestates.ISavestateCapable sc && sc.FrameCounter.HasValue)
            return sc.FrameCounter.Value;
        if (core is PsxAdapter psx && psx.FrameCounter.HasValue)
            return psx.FrameCounter.Value;
        if (core is Deco32Adapter deco32 && deco32.FrameCounter.HasValue)
            return deco32.FrameCounter.Value;
        return null;
    }

    private static long? TryGetProducedVideoFrameCounter(IEmulatorCore core)
    {
        if (core is EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter gauntlet)
            return gauntlet.VideoFrameCounter;
        return TryGetCoreFrameCounter(core);
    }

    private async void OnCapturePerfSnapshot(object? sender, RoutedEventArgs e)
    {
        string snapshot = BuildPerfSnapshot();

        if (PerfSnapshotText != null)
        {
            PerfSnapshotText.Text = snapshot;
            PerfSnapshotText.Focus();
            PerfSnapshotText.SelectAll();
        }

        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(snapshot);
                StatusText.Text = "Perf snapshot copied to clipboard.";
            }
            else
            {
                StatusText.Text = "Perf snapshot captured.";
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Perf snapshot captured; clipboard failed: {ex.Message}";
        }
    }

    private string BuildPerfSnapshot()
    {
        var sb = new StringBuilder();
        DateTime now = DateTime.Now;
        sb.AppendLine($"Perf snapshot {now:yyyy-MM-dd HH:mm:ss}");

        if (_core == null)
        {
            sb.AppendLine("Core: (none)");
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine($"Core: {_core.GetType().Name}");
        if (!string.IsNullOrWhiteSpace(_romPath))
            sb.AppendLine($"ROM: {_romPath}");

        long? frame = TryGetCoreFrameCounter(_core);
        sb.AppendLine($"Frame: {(frame.HasValue ? frame.Value.ToString() : "-")}");
        sb.AppendLine($"UI FPS: {FpsText?.Text ?? "FPS: -"}");
        sb.AppendLine($"Emu FPS: {EmuFpsText?.Text ?? "Emu FPS: -"}");
        sb.AppendLine($"Resolution: {ResolutionText?.Text ?? "Resolution: -"}");

        string perfText = GetCurrentCorePerfText(_core);
        if (!string.IsNullOrWhiteSpace(perfText))
        {
            sb.AppendLine();
            sb.AppendLine(perfText.TrimEnd());
        }

        return sb.ToString().TrimEnd();
    }

    private string GetCurrentCorePerfText(IEmulatorCore core)
    {
        if (core is SnesAdapter snes)
        {
            if (snes.TryGetFramePerfSummary(out string summary))
            {
                string? ppuSnapshot = snes.GetPpuDebugSnapshot();
                if (!string.IsNullOrWhiteSpace(ppuSnapshot))
                    return $"{summary}\n{ppuSnapshot}";
                return summary;
            }

            return "SNES perf unavailable. Start app/core with EUTHERDRIVE_SNES_PERF=1 for detailed counters.";
        }

        if (core is PsxAdapter psx && psx.TryGetFramePerfSummary(out string psxSummary))
            return psxSummary;

        if (core is MdTracerAdapter md && md.TryGetFramePerfSummary(out string mdSummary))
            return mdSummary;

        return "Perf snapshot not implemented for this core.";
    }

    private void UpdateAudioDebugText()
    {
        if (!_audioDebugEnabled || AudioDebugText == null)
            return;

        long now = Stopwatch.GetTimestamp();
        if (now - _audioDebugLastTicks < Stopwatch.Frequency)
            return;
        _audioDebugLastTicks = now;

        if (_core is not MdTracerAdapter)
        {
            SetAudioDebugText("Audio dbg: no tracing core");
            return;
        }

        if (!_audioEnabled || _audioEngine == null)
        {
            SetAudioDebugText("Audio dbg: disabled");
            return;
        }

        int buffered = _audioEngine.BufferedFrames;
        int target = AudioTargetBufferedFrames;
        double fpsTarget = GetLiveTargetFps();
        double fpsEmu = Volatile.Read(ref _emuActualFps);
        double acc = _audioFrameAccumulator;
        string ratioText = _audioDebugLastRatio > 0 ? _audioDebugLastRatio.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : "NA";
        string deltaText = _audioDebugLastDeltaCycles > 0 ? _audioDebugLastDeltaCycles.ToString(System.Globalization.CultureInfo.InvariantCulture) : "NA";
        string rateText = "rate=NA";
        string underrunText = "und=NA/NA";

        long statsNow = Stopwatch.GetTimestamp();
        long produced = _audioEngine.ProducedFramesTotal;
        long consumed = _audioEngine.ConsumedFramesTotal;
        long dropped = _audioEngine.DroppedFramesTotal;
        long underrunEvents = _audioEngine.UnderrunEventsTotal;
        long underrunFrames = _audioEngine.UnderrunFramesTotal;
        if (_audioDebugStatsLastTicks != 0)
        {
            double elapsedSec = (statsNow - _audioDebugStatsLastTicks) / (double)Stopwatch.Frequency;
            if (elapsedSec > 0)
            {
                long prodDelta = produced - _audioDebugLastProduced;
                long consDelta = consumed - _audioDebugLastConsumed;
                long dropDelta = dropped - _audioDebugLastDropped;
                long undEventsDelta = underrunEvents - _audioDebugLastUnderrunEvents;
                long undFramesDelta = underrunFrames - _audioDebugLastUnderrunFrames;
                double prodFps = prodDelta / elapsedSec;
                double consFps = consDelta / elapsedSec;
                double dropFps = dropDelta / elapsedSec;
                double undEventsPerSec = undEventsDelta / elapsedSec;
                double undFramesPerSec = undFramesDelta / elapsedSec;
                rateText = $"rate={prodFps:0}/{consFps:0} drop={dropFps:0}";
                underrunText = $"und={undEventsPerSec:0}/{undFramesPerSec:0}";
            }
        }
        _audioDebugStatsLastTicks = statsNow;
        _audioDebugLastProduced = produced;
        _audioDebugLastConsumed = consumed;
        _audioDebugLastDropped = dropped;
        _audioDebugLastUnderrunEvents = underrunEvents;
        _audioDebugLastUnderrunFrames = underrunFrames;

        string mode = AudioClockFrame ? "frame" : (_audioTimedEnabled ? "timed" : "cycles");
        string line1 =
            $"Audio dbg: buf={buffered}/{target} acc={acc:0.##} mode={mode} fps={fpsTarget:0.##} emu={fpsEmu:0.##}";
        string line2 =
            $"Rate: {rateText} {underrunText}";
        string line3 =
            $"Cycles: ratio={ratioText} dCyc={deltaText} pll={(AudioPllEnabled ? 1 : 0)} outpll={(AudioOutPllEnabledEnv ? 1 : 0)} drain={(AudioTimedDrainEnabledEnv ? 1 : 0)}";
        string text = line1 + Environment.NewLine + line2 + Environment.NewLine + line3;
        SetAudioDebugText(text);
        UpdateInputDebugText();
    }

    private void UpdateInputDebugText()
    {
        if (InputDebugText == null)
            return;
        MdTracerAdapter.SetPadUiTrace(_inputTraceEnabled);
        InputDebugText.Text = MdTracerAdapter.GetPadUiText() ?? string.Empty;
    }

    private void OnPad2MirrorToggle(object? sender, RoutedEventArgs e)
    {
        _pad2MirrorEnabled = Pad2MirrorCheck?.IsChecked == true;
    }

    private void OnInputTraceToggle(object? sender, RoutedEventArgs e)
    {
        _inputTraceEnabled = InputTraceCheck?.IsChecked == true;
        MdTracerAdapter.SetPadUiTrace(_inputTraceEnabled);
        if (!_inputTraceEnabled && InputDebugText != null)
            InputDebugText.Text = string.Empty;
    }

    private void SetAudioDebugText(string text)
    {
        if (AudioDebugText == null)
            return;
        if (string.Equals(_audioDebugLastText, text, StringComparison.Ordinal))
            return;
        _audioDebugLastText = text;
        AudioDebugText.Text = text;
    }

    private void OnAudioDebugToggle(object? sender, RoutedEventArgs e)
    {
        _audioDebugEnabled = AudioDebugCheck?.IsChecked == true;
        UpdateAudioDebugTimer();
        if (!_audioDebugEnabled && AudioDebugText != null)
            AudioDebugText.Text = string.Empty;
    }

    private void UpdateAudioDebugTimer()
    {
        if (_audioDebugEnabled)
        {
            if (_audioDebugTimer == null)
                _audioDebugTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => UpdateAudioDebugText());
            _audioDebugTimer.Start();
        }
        else
        {
            _audioDebugTimer?.Stop();
        }
    }

    private void ApplyConsoleSilence()
    {
        if (TraceConsoleEnabled)
            return;
        _originalConsoleOut ??= Console.Out;
        Console.SetOut(TextWriter.Null);
        Console.SetError(TextWriter.Null);
    }

    private void SubmitAudio()
    {
        if (_audioEngine != null)
            return;

        if (_core is null || _audioOutput is null)
            return;

        var audio = _core.GetAudioBuffer(out int sampleRate, out int channels);
        if (audio.IsEmpty)
        {
            // Debug hard-mute mode: if both MD sources are explicitly disabled,
            // flush backend queue so stale OpenAL buffers cannot masquerade as live hiss.
            bool mdHardMute =
                string.Equals(Environment.GetEnvironmentVariable("EUTHERDRIVE_YM"), "0", StringComparison.Ordinal)
                && string.Equals(Environment.GetEnvironmentVariable("EUTHERDRIVE_DISABLE_PSG"), "1", StringComparison.Ordinal);
            if (mdHardMute)
                _audioOutput.Stop();

            if (TraceAudioLevel)
                Console.WriteLine("[AUDLVL] pcm EMPTY");
            return;
        }

        if (TraceAudioLevel)
        {
            int peak = 0;
            for (int i = 0; i < audio.Length; i++)
            {
                int v = audio[i];
                if (v < 0) v = -v;
                if (v > peak) peak = v;
            }
            Console.WriteLine($"[AUDLVL] peak={peak} samples={audio.Length} rate={sampleRate} channels={channels}");
        }

        _audioOutput.Start(sampleRate, channels);
        _audioOutput.Submit(audio);
    }

    private static bool IsArcadeInputCore(IEmulatorCore core)
    {
        return core is McsArcadeAdapter
            or Pgm2Adapter
            or KovPgmAdapter
            or NeoGeoAdapter
            or OutZoneAdapter
            or EutherDrive.Core.Arcade.Technos.XainSleenaAdapter
            or Cps1DinoAdapter
            or EutherDrive.Core.Arcade.Cps2.Cps2DdsomAdapter
            or EutherDrive.Core.Arcade.System32.System32Adapter
            or Deco32Adapter
            or BoogwingAdapter
            or EutherDrive.Core.Arcade.Konami.TmntAdapter
            or TaitoF2ThunderFoxAdapter
            or BatsugunAdapter
            or ArkanoidAdapter
            or EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter
            or HshavocAdapter;
    }

    private void ApplyInputToCore(IEmulatorCore core)
    {
        UpdateGamepadState(mapStickToDpad: core is not Ps2Adapter);

        bool isSnes = core is SnesAdapter;
        bool isPce = core is PceCdAdapter;
        bool isNes = core is NesAdapter;
        bool isGb = core is GbAdapter;
        bool isGba = core is GbaAdapter;
        bool isPsx = core is PsxAdapter;
        bool isMcsArcadeLike = IsArcadeInputCore(core);
        bool isSnesLike = isSnes || isNes || isGb || isGba;
        var mappingSet = isMcsArcadeLike ? _inputMappings.Arcade : (isPsx ? _inputMappings.Psx : (isSnesLike ? _inputMappings.Snes : (isPce ? _inputMappings.Pce : _inputMappings.MdSms)));
        bool up;
        bool down;
        bool left;
        bool right;
        bool a;
        bool b;
        bool c;
        bool start;
        bool pause;
        bool x;
        bool y;
        bool z;
        bool mode;
        bool l2 = false;
        bool r2 = false;
        bool mouseLeft = false;
        bool mouseRight = false;
        bool mouseUp = false;
        bool mouseDown = false;
        bool mousePrimaryDown = false;
        bool mouseSecondaryDown = false;
        bool mouseCaptureActive = false;
        bool up2 = false;
        bool down2 = false;
        bool left2 = false;
        bool right2 = false;
        bool a2 = false;
        bool b2 = false;
        bool c2 = false;
        bool start2 = false;
        bool x2 = false;
        bool y2 = false;
        bool z2 = false;
        bool mode2 = false;
        PadType padType;
        int autoMask;
        int autoRate;
        // Use configured keyboard mappings
        up    = mappingSet.KeyboardMappings.TryGetValue("Up", out Key upKey) && IsKeyDownMapped(upKey);
        down  = mappingSet.KeyboardMappings.TryGetValue("Down", out Key downKey) && IsKeyDownMapped(downKey);
        left  = mappingSet.KeyboardMappings.TryGetValue("Left", out Key leftKey) && IsKeyDownMapped(leftKey);
        right = mappingSet.KeyboardMappings.TryGetValue("Right", out Key rightKey) && IsKeyDownMapped(rightKey);
        var keyboardDirections = (up, down, left, right);
        a     = mappingSet.KeyboardMappings.TryGetValue("A", out Key aKey) && IsKeyDownMapped(aKey);
        b     = mappingSet.KeyboardMappings.TryGetValue("B", out Key bKey) && IsKeyDownMapped(bKey);
        c     = mappingSet.KeyboardMappings.TryGetValue("C", out Key cKey) && IsKeyDownMapped(cKey);
        start = mappingSet.KeyboardMappings.TryGetValue("Start", out Key startKey) && IsKeyDownMapped(startKey);
        pause = mappingSet.KeyboardMappings.TryGetValue("Pause", out Key pauseKey) && IsKeyDownMapped(pauseKey);
        x     = mappingSet.KeyboardMappings.TryGetValue("X", out Key xKey) && IsKeyDownMapped(xKey);
        y     = mappingSet.KeyboardMappings.TryGetValue("Y", out Key yKey) && IsKeyDownMapped(yKey);
        z     = mappingSet.KeyboardMappings.TryGetValue("Z", out Key zKey) && IsKeyDownMapped(zKey);
        if (isPsx)
        {
            l2 = mappingSet.KeyboardMappings.TryGetValue("L2", out Key l2Key) && IsKeyDownMapped(l2Key);
            r2 = mappingSet.KeyboardMappings.TryGetValue("R2", out Key r2Key) && IsKeyDownMapped(r2Key);
            ConsumePsxMousePadState(
                out mouseLeft,
                out mouseRight,
                out mouseUp,
                out mouseDown,
                out mousePrimaryDown,
                out mouseSecondaryDown,
                out mouseCaptureActive);
        }
        if (isMcsArcadeLike)
            mode = mappingSet.KeyboardMappings.TryGetValue("Coin", out Key coinKey) && IsKeyDownMapped(coinKey);
        else if (isPce || isNes)
            mode = mappingSet.KeyboardMappings.TryGetValue("Select", out Key selKey) && IsKeyDownMapped(selKey);
        else
            mode = mappingSet.KeyboardMappings.TryGetValue("Mode", out Key modeKey) && IsKeyDownMapped(modeKey);
        padType = (PadType)Volatile.Read(ref _padTypeRaw);

        if (isSnesLike)
        {
            if (mappingSet.KeyboardMappings.TryGetValue("L", out Key lKey) && IsKeyDownMapped(lKey))
                z = true;
            if (mappingSet.KeyboardMappings.TryGetValue("R", out Key rKey) && IsKeyDownMapped(rKey))
                c = true;
            if (mappingSet.KeyboardMappings.TryGetValue("Select", out Key selKey) && IsKeyDownMapped(selKey))
                mode = true;
        }

        // Combine with gamepad inputs if mapped
        if (mappingSet.GamepadMappings.TryGetValue("Up", out GamepadButton gpUp) && gpUp != GamepadButton.None)
            up |= IsGamepadButtonPressed(gpUp);
        if (mappingSet.GamepadMappings.TryGetValue("Down", out GamepadButton gpDown) && gpDown != GamepadButton.None)
            down |= IsGamepadButtonPressed(gpDown);
        if (mappingSet.GamepadMappings.TryGetValue("Left", out GamepadButton gpLeft) && gpLeft != GamepadButton.None)
            left |= IsGamepadButtonPressed(gpLeft);
        if (mappingSet.GamepadMappings.TryGetValue("Right", out GamepadButton gpRight) && gpRight != GamepadButton.None)
            right |= IsGamepadButtonPressed(gpRight);
        if (mappingSet.GamepadMappings.TryGetValue("A", out GamepadButton gpA) && gpA != GamepadButton.None)
            a |= IsGamepadButtonPressed(gpA);
        if (mappingSet.GamepadMappings.TryGetValue("B", out GamepadButton gpB) && gpB != GamepadButton.None)
            b |= IsGamepadButtonPressed(gpB);
        if (mappingSet.GamepadMappings.TryGetValue("C", out GamepadButton gpC) && gpC != GamepadButton.None)
            c |= IsGamepadButtonPressed(gpC);
        if (mappingSet.GamepadMappings.TryGetValue("Start", out GamepadButton gpStart) && gpStart != GamepadButton.None)
            start |= IsGamepadButtonPressed(gpStart);
        if (mappingSet.GamepadMappings.TryGetValue("Pause", out GamepadButton gpPause) && gpPause != GamepadButton.None)
            pause |= IsGamepadButtonPressed(gpPause);
        if (mappingSet.GamepadMappings.TryGetValue("X", out GamepadButton gpX) && gpX != GamepadButton.None)
            x |= IsGamepadButtonPressed(gpX);
        if (mappingSet.GamepadMappings.TryGetValue("Y", out GamepadButton gpY) && gpY != GamepadButton.None)
            y |= IsGamepadButtonPressed(gpY);
        if (mappingSet.GamepadMappings.TryGetValue("Z", out GamepadButton gpZ) && gpZ != GamepadButton.None)
            z |= IsGamepadButtonPressed(gpZ);
        if (isPsx)
        {
            if (mappingSet.GamepadMappings.TryGetValue("L2", out GamepadButton gpL2) && gpL2 != GamepadButton.None)
                l2 |= IsGamepadButtonPressed(gpL2);
            if (mappingSet.GamepadMappings.TryGetValue("R2", out GamepadButton gpR2) && gpR2 != GamepadButton.None)
                r2 |= IsGamepadButtonPressed(gpR2);
        }
        if (isMcsArcadeLike)
        {
            if (mappingSet.GamepadMappings.TryGetValue("Coin", out GamepadButton gpCoin) && gpCoin != GamepadButton.None)
                mode |= IsGamepadButtonPressed(gpCoin);
        }
        else if (isPce || isNes)
        {
            if (mappingSet.GamepadMappings.TryGetValue("Select", out GamepadButton gpSelPce) && gpSelPce != GamepadButton.None)
                mode |= IsGamepadButtonPressed(gpSelPce);
        }
        else
        {
            if (mappingSet.GamepadMappings.TryGetValue("Mode", out GamepadButton gpMode) && gpMode != GamepadButton.None)
                mode |= IsGamepadButtonPressed(gpMode);
        }

        // Gamepad 2 mappings (no keyboard for P2)
        if (_activeGamepad2 != IntPtr.Zero && mappingSet.Gamepad2Mappings.Count > 0)
        {
            if (mappingSet.Gamepad2Mappings.TryGetValue("Up", out GamepadButton gp2Up) && gp2Up != GamepadButton.None)
                up2 |= IsGamepad2ButtonPressed(gp2Up);
            if (mappingSet.Gamepad2Mappings.TryGetValue("Down", out GamepadButton gp2Down) && gp2Down != GamepadButton.None)
                down2 |= IsGamepad2ButtonPressed(gp2Down);
            if (mappingSet.Gamepad2Mappings.TryGetValue("Left", out GamepadButton gp2Left) && gp2Left != GamepadButton.None)
                left2 |= IsGamepad2ButtonPressed(gp2Left);
            if (mappingSet.Gamepad2Mappings.TryGetValue("Right", out GamepadButton gp2Right) && gp2Right != GamepadButton.None)
                right2 |= IsGamepad2ButtonPressed(gp2Right);
            if (mappingSet.Gamepad2Mappings.TryGetValue("A", out GamepadButton gp2A) && gp2A != GamepadButton.None)
                a2 |= IsGamepad2ButtonPressed(gp2A);
            if (mappingSet.Gamepad2Mappings.TryGetValue("B", out GamepadButton gp2B) && gp2B != GamepadButton.None)
                b2 |= IsGamepad2ButtonPressed(gp2B);
            if (mappingSet.Gamepad2Mappings.TryGetValue("C", out GamepadButton gp2C) && gp2C != GamepadButton.None)
                c2 |= IsGamepad2ButtonPressed(gp2C);
            if (mappingSet.Gamepad2Mappings.TryGetValue("Start", out GamepadButton gp2Start) && gp2Start != GamepadButton.None)
                start2 |= IsGamepad2ButtonPressed(gp2Start);
            if (mappingSet.Gamepad2Mappings.TryGetValue("X", out GamepadButton gp2X) && gp2X != GamepadButton.None)
                x2 |= IsGamepad2ButtonPressed(gp2X);
            if (mappingSet.Gamepad2Mappings.TryGetValue("Y", out GamepadButton gp2Y) && gp2Y != GamepadButton.None)
                y2 |= IsGamepad2ButtonPressed(gp2Y);
            if (mappingSet.Gamepad2Mappings.TryGetValue("Z", out GamepadButton gp2Z) && gp2Z != GamepadButton.None)
                z2 |= IsGamepad2ButtonPressed(gp2Z);
            if (isMcsArcadeLike)
            {
                if (mappingSet.Gamepad2Mappings.TryGetValue("Coin", out GamepadButton gp2Coin) && gp2Coin != GamepadButton.None)
                    mode2 |= IsGamepad2ButtonPressed(gp2Coin);
            }
            else if (isPce || isNes)
            {
                if (mappingSet.Gamepad2Mappings.TryGetValue("Select", out GamepadButton gp2SelPce) && gp2SelPce != GamepadButton.None)
                    mode2 |= IsGamepad2ButtonPressed(gp2SelPce);
            }
            else
            {
                if (mappingSet.Gamepad2Mappings.TryGetValue("Mode", out GamepadButton gp2Mode) && gp2Mode != GamepadButton.None)
                    mode2 |= IsGamepad2ButtonPressed(gp2Mode);
            }
        }

        if ((core is MdTracerAdapter smsAdapter && smsAdapter.IsMasterSystemMode) ||
            (core is SmsGgAdapter smsGgAdapter && smsGgAdapter.IsMasterSystemMode))
        {
            // SMS Pause uses dedicated Pause mapping (separate from MD Start).
            start = pause;

            // SMS pads only have 2 buttons; ignore MD-only buttons to avoid accidental triggers.
            x = false;
            y = false;
            z = false;
            mode = false;
        }

        if (isSnesLike)
        {
            // SNES uses L/R/Select instead of C/Mode.
            if (mappingSet.GamepadMappings.TryGetValue("L", out GamepadButton gpL) && gpL != GamepadButton.None)
                z |= IsGamepadButtonPressed(gpL);
            if (mappingSet.GamepadMappings.TryGetValue("R", out GamepadButton gpR) && gpR != GamepadButton.None)
                c |= IsGamepadButtonPressed(gpR);
            if (mappingSet.GamepadMappings.TryGetValue("Select", out GamepadButton gpSel) && gpSel != GamepadButton.None)
                mode |= IsGamepadButtonPressed(gpSel);
        }

        if (isMcsArcadeLike)
        {
            bool coinHeld = mode;
            if (coinHeld && !_arcadeCoinHeldLastFrame)
                Interlocked.Exchange(ref _coinPulseFrames, 2);
            _arcadeCoinHeldLastFrame = coinHeld;
            mode = ConsumeCoinPulseFrame();
        }
        else
        {
            _arcadeCoinHeldLastFrame = false;
        }

        autoMask = Volatile.Read(ref _autoFireMask);
        autoRate = Volatile.Read(ref _autoFireRateHz);
        long nowTicks = Stopwatch.GetTimestamp();
        if ((autoMask & AutoFireBitA) != 0 && a)
            a = IsAutoFireActive(nowTicks, autoRate);
        if ((autoMask & AutoFireBitB) != 0 && b)
            b = IsAutoFireActive(nowTicks, autoRate);
        if ((autoMask & AutoFireBitC) != 0 && c)
            c = IsAutoFireActive(nowTicks, autoRate);
        if ((autoMask & AutoFireBitX) != 0 && x)
            x = IsAutoFireActive(nowTicks, autoRate);
        if ((autoMask & AutoFireBitY) != 0 && y)
            y = IsAutoFireActive(nowTicks, autoRate);
        if ((autoMask & AutoFireBitZ) != 0 && z)
            z = IsAutoFireActive(nowTicks, autoRate);

        if (isPsx && mouseCaptureActive)
        {
            if (mouseLeft)
                left = true;
            if (mouseRight)
                right = true;

            if (mouseUp)
                up = true;
            if (mouseDown)
                down = true;

            a |= mousePrimaryDown;
            b |= mouseSecondaryDown;
        }

        if (isPsx && core is IExtendedInputHandler extendedInputHandler)
        {
            extendedInputHandler.SetExtendedInputState(new ExtendedInputState(
                Up: up,
                Down: down,
                Left: left,
                Right: right,
                South: a,
                East: b,
                West: c,
                North: x,
                Start: start,
                Select: mode,
                Menu: false,
                L1: y,
                L2: l2,
                R1: z,
                R2: r2,
                PadType: padType));
            return;
        }

        MdTracerAdapter.SetPad2Mirror(_pad2MirrorEnabled);
        core.SetInputState(up, down, left, right, a, b, c, start, x, y, z, mode, padType);
        if (core is Ps2Adapter ps2)
        {
            ApplyPs2Sticks(ps2, keyboardDirections.up, keyboardDirections.down,
                keyboardDirections.left, keyboardDirections.right);
            // Reuse the configurable PlayStation triggers without remapping existing PS2 buttons.
            var psx = _inputMappings.Psx;
            bool Trigger(string name) =>
                (psx.KeyboardMappings.TryGetValue(name, out var key) && IsKeyDownMapped(key)) ||
                (psx.GamepadMappings.TryGetValue(name, out var button) && IsGamepadButtonPressed(button));
            ps2.System.IopBus.Sio2.SetPadExtraButtons(Trigger("L2"), Trigger("R2"),
                IsGamepadButtonPressed(GamepadButton.LeftThumb), IsGamepadButtonPressed(GamepadButton.RightThumb));
        }
        if (core is MdTracerAdapter adapter)
            adapter.SetPad2InputState(up2, down2, left2, right2, a2, b2, c2, start2, x2, y2, z2, mode2, padType);
        else if (core is BoogwingAdapter boogwingAdapter)
            boogwingAdapter.SetPad2InputState(up2, down2, left2, right2, a2, b2, c2, start2, x2, y2, z2, mode2, padType);
        else if (core is Pgm2Adapter pgm2Adapter)
            pgm2Adapter.SetPad2InputState(up2, down2, left2, right2, a2, b2, c2, start2, x2, y2, z2, mode2, padType);
        else if (core is EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter gauntletAdapter)
            gauntletAdapter.SetPad2InputState(up2, down2, left2, right2, a2, b2, c2, start2 || start, x2, y2, z2, mode2 || mode, padType);
        else if (core is SnesAdapter snesAdapter)
            snesAdapter.SetInputState2(up2, down2, left2, right2, a2, b2, c2, start2, x2, y2, z2, mode2);
        if (TracePadMapping)
        {
            string gp1Down;
            string gp2DownStr;
            lock (_gamepadStateLock)
            {
                gp1Down = _gamepad1ButtonsDown.Count == 0 ? "-" : string.Join(",", _gamepad1ButtonsDown);
                gp2DownStr = _gamepad2ButtonsDown.Count == 0 ? "-" : string.Join(",", _gamepad2ButtonsDown);
            }
            Console.WriteLine($"[PADMAP] gp1down={gp1Down} gp2down={gp2DownStr} | a={a} b={b} c={c} start={start} pause={pause} x={x} y={y} z={z} mode={mode}");
        }

        // StatusText uppdateras i Tick()
    }

    private bool IsGamepadButtonPressed(GamepadButton button)
    {
        if (!_sdlInputInitialized || _sdl == null || _activeGamepad1 == IntPtr.Zero)
            return false;
        lock (_gamepadStateLock)
        {
            return _gamepad1ButtonsDown.Contains(button);
        }
    }

    private bool IsGamepad2ButtonPressed(GamepadButton button)
    {
        if (!_sdlInputInitialized || _sdl == null || _activeGamepad2 == IntPtr.Zero)
            return false;
        lock (_gamepadStateLock)
        {
            return _gamepad2ButtonsDown.Contains(button);
        }
    }

    private unsafe void ApplyPs2Sticks(Ps2Adapter ps2, bool up, bool down, bool left, bool right)
    {
        short lx = 0, ly = 0, rx = 0, ry = 0;
        lock (_gamepadStateLock)
        {
            if (_sdlInputInitialized && _sdl != null && _activeGamepad1 != IntPtr.Zero)
            {
                var pad = (Silk.NET.SDL.GameController*)_activeGamepad1;
                short Axis(GameControllerAxis axis)
                {
                    short value = _sdl.GameControllerGetAxis(pad, axis);
                    return value is > -4096 and < 4096 ? (short)0 : value;
                }
                lx = Axis(GameControllerAxis.Leftx);
                ly = Axis(GameControllerAxis.Lefty);
                rx = Axis(GameControllerAxis.Rightx);
                ry = Axis(GameControllerAxis.Righty);
            }
        }

        // Keyboard directions also drive the left stick. Keep the physical D-pad independent.
        if (left != right) lx = left ? short.MinValue : short.MaxValue;
        if (up != down) ly = up ? short.MinValue : short.MaxValue;
        ps2.System.IopBus.Sio2.SetPadSticks(lx, ly, rx, ry);
    }

    private void UpdateGamepadState(bool mapStickToDpad = true)
    {
        if (!_sdlInputInitialized || _sdl == null)
            return;

        lock (_gamepadStateLock)
        {
        EnsureGamepadsConnected();
        if (_activeGamepad1 == IntPtr.Zero && _activeGamepad2 == IntPtr.Zero)
            return;

        _sdl.PumpEvents();

        if (_activeGamepad1 != IntPtr.Zero)
            UpdateGamepadStateFor(_activeGamepad1, _gamepad1ButtonsDown, _gamepad1ButtonsDownPrev, ref _lastGamepad1ButtonPressed, mapStickToDpad);
        if (_activeGamepad2 != IntPtr.Zero)
            UpdateGamepadStateFor(_activeGamepad2, _gamepad2ButtonsDown, _gamepad2ButtonsDownPrev, ref _lastGamepad2ButtonPressed);
        }
    }

    private void UpdateGamepadStateFor(
        IntPtr controllerPtr,
        HashSet<GamepadButton> down,
        HashSet<GamepadButton> prev,
        ref int lastPressed,
        bool mapStickToDpad = true)
    {
        prev.Clear();
        prev.UnionWith(down);
        down.Clear();

        foreach (var button in s_gamepadButtonsToPoll)
        {
            if (GetGamepadButtonState(controllerPtr, button))
                down.Add(button);
        }

        if (mapStickToDpad)
            AddLeftStickDirectionalButtons(controllerPtr, down);

        if (TracePadRaw && !down.SetEquals(prev))
        {
            string raw = down.Count == 0 ? "-" : string.Join(",", down);
            Console.WriteLine($"[PADRAW] down={raw}");
        }

        foreach (var button in down)
        {
            if (!prev.Contains(button))
                Interlocked.Exchange(ref lastPressed, (int)button);
        }
    }

    private void EnsureGamepadsConnected()
    {
        if (_activeGamepad1 != IntPtr.Zero)
        {
            unsafe
            {
                var controller = (Silk.NET.SDL.GameController*)_activeGamepad1;
                if (_sdl!.GameControllerGetAttached(controller) == 0)
                    CloseGamepad(ref _activeGamepad1, _gamepad1ButtonsDown, _gamepad1ButtonsDownPrev);
            }
        }

        if (_activeGamepad2 != IntPtr.Zero)
        {
            unsafe
            {
                var controller = (Silk.NET.SDL.GameController*)_activeGamepad2;
                if (_sdl!.GameControllerGetAttached(controller) == 0)
                    CloseGamepad(ref _activeGamepad2, _gamepad2ButtonsDown, _gamepad2ButtonsDownPrev);
            }
        }

        if (_activeGamepad1 == IntPtr.Zero || _activeGamepad2 == IntPtr.Zero)
        {
            long now = Stopwatch.GetTimestamp();
            if (now - _lastGamepadScanTicks < Stopwatch.Frequency * 2)
                return;

            _lastGamepadScanTicks = now;
            TryOpenGamepads();
        }
    }

    private bool GetGamepadButtonState(IntPtr controllerPtr, GamepadButton button)
    {
        if (controllerPtr == IntPtr.Zero || _sdl == null)
            return false;

        if (button == GamepadButton.LeftTrigger)
            return GetTriggerState(controllerPtr, GameControllerAxis.Triggerleft);
        if (button == GamepadButton.RightTrigger)
            return GetTriggerState(controllerPtr, GameControllerAxis.Triggerright);

        if (!sdlButtonMap.TryGetValue(button, out var sdlButton))
            return false;

        unsafe
        {
            var controller = (Silk.NET.SDL.GameController*)controllerPtr;
            return _sdl.GameControllerGetButton(controller, sdlButton) != 0;
        }
    }

    private void AddLeftStickDirectionalButtons(IntPtr controllerPtr, HashSet<GamepadButton> down)
    {
        if (controllerPtr == IntPtr.Zero || _sdl == null)
            return;

        const short deadZone = 12000;
        unsafe
        {
            var controller = (Silk.NET.SDL.GameController*)controllerPtr;
            short x = _sdl.GameControllerGetAxis(controller, GameControllerAxis.Leftx);
            short y = _sdl.GameControllerGetAxis(controller, GameControllerAxis.Lefty);
            if (x <= -deadZone)
                down.Add(GamepadButton.DPadLeft);
            else if (x >= deadZone)
                down.Add(GamepadButton.DPadRight);

            if (y <= -deadZone)
                down.Add(GamepadButton.DPadUp);
            else if (y >= deadZone)
                down.Add(GamepadButton.DPadDown);
        }
    }

    private bool GetTriggerState(IntPtr controllerPtr, GameControllerAxis axis)
    {
        unsafe
        {
            var controller = (Silk.NET.SDL.GameController*)controllerPtr;
            short value = _sdl!.GameControllerGetAxis(controller, axis);
            return value > 16000;
        }
    }

    private void TryOpenGamepads()
    {
        if (_sdl == null)
            return;

        int count = _sdl.NumJoysticks();
        for (int i = 0; i < count; i++)
        {
            if (_sdl.IsGameController(i) == 0)
                continue;

            unsafe
            {
                var controller = _sdl.GameControllerOpen(i);
                if (controller != null)
                {
                    if (_activeGamepad1 == IntPtr.Zero)
                    {
                        _activeGamepad1 = (IntPtr)controller;
                        _gamepad1ButtonsDown.Clear();
                        _gamepad1ButtonsDownPrev.Clear();
                        Console.WriteLine($"[Gamepad] Connected gamepad 1 index {i}");
                    }
                    else if (_activeGamepad2 == IntPtr.Zero)
                    {
                        _activeGamepad2 = (IntPtr)controller;
                        _gamepad2ButtonsDown.Clear();
                        _gamepad2ButtonsDownPrev.Clear();
                        Console.WriteLine($"[Gamepad] Connected gamepad 2 index {i}");
                    }
                    else
                    {
                        _sdl.GameControllerClose(controller);
                    }
                    if (_activeGamepad1 != IntPtr.Zero && _activeGamepad2 != IntPtr.Zero)
                        return;
                }
            }
        }
    }

    private void CloseGamepad(ref IntPtr controllerPtr, HashSet<GamepadButton> down, HashSet<GamepadButton> prev)
    {
        if (controllerPtr == IntPtr.Zero || _sdl == null)
            return;

        unsafe
        {
            var controller = (Silk.NET.SDL.GameController*)controllerPtr;
            _sdl.GameControllerClose(controller);
        }
        controllerPtr = IntPtr.Zero;
        down.Clear();
        prev.Clear();
    }

    private GamepadButton? TryConsumeLastGamepad1ButtonPressed()
    {
        int button = Interlocked.Exchange(ref _lastGamepad1ButtonPressed, (int)GamepadButton.None);
        if (button == (int)GamepadButton.None)
            return null;
        return (GamepadButton)button;
    }

    private GamepadButton? TryConsumeLastGamepad2ButtonPressed()
    {
        int button = Interlocked.Exchange(ref _lastGamepad2ButtonPressed, (int)GamepadButton.None);
        if (button == (int)GamepadButton.None)
            return null;
        return (GamepadButton)button;
    }

    private static bool IsAutoFireActive(long nowTicks, int rateHz)
    {
        if (rateHz <= 0)
            return true;

        long periodTicks = (long)(Stopwatch.Frequency / (double)rateHz);
        if (periodTicks <= 1)
            return true;

        long halfPeriod = Math.Max(1, periodTicks / 2);
        return (nowTicks % periodTicks) < halfPeriod;
    }


    private int _lastPresentedWidth;
    private int _lastPresentedHeight;

    private void EnsureBitmapFromCore()
    {
        if (_core == null) return;

        _ = _core.GetFrameBuffer(out var w, out var h, out _);
        EnsureBitmapFromCore(w, h);
    }

    private void EnsureBitmapFromCore(int w, int h)
    {
        if (w <= 0 || h <= 0)
            throw new InvalidOperationException($"Core returned invalid size {w}x{h}.");

        if (_renderSurface == null)
        {
            _renderSurface = CreateRenderSurface();
            UpdateRenderBackendUi();
        }
        EnsureDesktopRenderViewAttached();
        bool recreated = _renderSurface.EnsureSize(w, h);
        if (recreated || ScreenSurfaceHost.Children.Count == 0)
        {
            if (TraceUiRender)
                Console.WriteLine($"[MainWindow] Recreating bitmap: {_lastPresentedWidth}x{_lastPresentedHeight} -> {w}x{h}");
            if (SplashImage != null && !string.IsNullOrWhiteSpace(_romPath))
                SplashImage.IsVisible = false;

            _lastPresentedWidth = w;
            _lastPresentedHeight = h;
        }

        // Presentation size is decided after core-specific aspect handling in RenderFrame.
    }

    private void EnsureDesktopRenderViewAttached()
    {
        if (_renderSurface == null)
            return;

        Control view = _renderSurface.View;
        bool useDetachedNativeOverlay = UsesDetachedNativeOverlayHost();
        Panel? targetHost = useDetachedNativeOverlay ? NativeScreenOverlayHost : ScreenSurfaceHost;
        Panel? alternateHost = useDetachedNativeOverlay ? ScreenSurfaceHost : NativeScreenOverlayHost;
        if (targetHost == null)
            return;

        if (view.Parent is Panel existingParent
            && !ReferenceEquals(existingParent, targetHost))
        {
            existingParent.Children.Remove(view);
        }

        if (alternateHost != null && alternateHost.Children.Contains(view))
            alternateHost.Children.Remove(view);

        if (!targetHost.Children.Contains(view))
        {
            targetHost.Children.Clear();
            targetHost.Children.Add(view);
        }

        if (useDetachedNativeOverlay)
        {
            if (ScreenSurfaceHost.Children.Contains(view))
                ScreenSurfaceHost.Children.Remove(view);
        }
        else
        {
            if (NativeScreenOverlayHost != null && NativeScreenOverlayHost.Children.Contains(view))
                NativeScreenOverlayHost.Children.Remove(view);

            view.Width = double.NaN;
            view.Height = double.NaN;
        }

        UpdatePresentationLayout();
    }

    private IGameRenderSurface CreateRenderSurface()
    {
        return _renderBackendMode switch
        {
            RenderBackendMode.OpenGl => CreateAcceleratedRenderSurface(),
            RenderBackendMode.Vulkan => new VulkanRenderSurface(),
            _ => new WriteableBitmapRenderSurface()
        };
    }

    private IGameRenderSurface CreateAcceleratedRenderSurface()
    {
        if (ShouldUseNativeDesktopPsxPresenter(_core))
            return new SdlNativeRenderSurface();

        return new OpenGlRenderSurface();
    }

    private long _lastCoreFrameId = -1;
    private int _presentTickCounter;
    private int _presentLogInterval = 60;
    private long _uiProfileRunFrameTicks;
    private long _uiProfileAudioTicks;
    private long _uiProfileSubmitTicks;
    private long _uiProfileRenderTicks;
    private long _uiProfilePresentCount;
    private long _uiProfileLastPresentTicks;
    private long _uiProfileMaxPresentGapTicks;
    private double _presentationTargetWidth;
    private double _presentationTargetHeight;
    private bool _detachedNativeOverlayBoundsValid;

    private void ResetPresentationState(bool clearBitmap)
    {
        _presentRequests.Clear();
        _publishedDariusFrame.Clear();
        _glSwapPresentBuffer = Array.Empty<byte>();
        _presentSnapshotBuffer = Array.Empty<byte>();
        _tateFrameBuffer = Array.Empty<byte>();
        _psxInterlaceReconstructor.Reset();
        _lastCoreFrameId = -1;
        _presentTickCounter = 0;
        _uiPresentTimerTargetFps = -1;
        _lastPresentedWidth = 0;
        _lastPresentedHeight = 0;
        _presentedFrames = 0;
        _uiProfileLastPresentTicks = 0;
        _detachedNativeOverlayBoundsValid = false;

        if (!clearBitmap)
            return;

        if (_renderSurface is IDisposable disposableRenderSurface)
            disposableRenderSurface.Dispose();
        else
            _renderSurface?.Reset();
        _renderSurface = null;
        _presentationTargetWidth = 0;
        _presentationTargetHeight = 0;
        ScreenSurfaceHost.Children.Clear();
        UpdateRenderBackendUi();
    }

    private unsafe void RenderFrame(IEmulatorCore core)
    {
        if (!ReferenceEquals(core, _core))
            return;

        long renderStart = TraceUiProfile ? Stopwatch.GetTimestamp() : 0;
        int publishedWidth = 0, publishedHeight = 0, publishedStride = 0;
        long publishedFrameId = 0;
        if (core is DariusGaidenAdapter && !_emuRunning)
        {
            // Renderer changes can request a redraw while emulation is paused.
            lock (_coreAudioLock)
            {
                var pausedFrame = core.GetFrameBuffer(out int pw, out int ph, out int ps);
                _publishedDariusFrame.Publish(core, pausedFrame, pw, ph, ps,
                    TryGetCoreFrameCounter(core) ?? 0);
            }
        }
        if (core is DariusGaidenAdapter && !_publishedDariusFrame.TryCopy(core,
                ref _presentSnapshotBuffer, out publishedWidth, out publishedHeight,
                out publishedStride, out publishedFrameId))
            return;
        long currentFrameId = core is DariusGaidenAdapter
            ? publishedFrameId
            : TryGetCoreFrameCounter(core) ?? _presentTickCounter;
        if (core is InterlaceTestCore itc)
            currentFrameId = itc.GetFrameId();

        // Check if this is actually a new frame
        bool isNewFrame = currentFrameId != _lastCoreFrameId;
        _lastCoreFrameId = currentFrameId;

        // Only log when frame changes (for debugging flicker)
        if (isNewFrame)
        {
            if (TraceUiPresent)
                Console.WriteLine($"[Present] tick={_presentTickCounter} NEW_FRAME frameId={currentFrameId}");
        }
        _presentTickCounter++;

        if (!isNewFrame && SkipDuplicateFrames)
            return;

        if (SkipUiBlitEnabled)
        {
            if (!_earlyMagentaReported && _earlyMagentaTimer.IsRunning)
            {
                _earlyMagentaReported = true;
                _earlyMagentaTimer.Stop();
                if (TraceUiPresent)
                    Console.WriteLine($"[MainWindow] Early magenta ready after {_earlyMagentaTimer.Elapsed.TotalMilliseconds:0.0} ms");
            }
            return;
        }

        bool forceOpaque = ForceOpaqueCheck?.IsChecked == true;
        forceOpaque |= core is McsArcadeAdapter
            or Pgm2Adapter
            or KovPgmAdapter
            or NeoGeoAdapter
            or OutZoneAdapter
            or BatsugunAdapter
            or DariusGaidenAdapter
            or TaitoF2ThunderFoxAdapter
            or ArkanoidAdapter
            or BoogwingAdapter
            or EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter
            or EutherDrive.Core.Arcade.Technos.XainSleenaAdapter;
        var blitOptions = CreateCurrentFrameBlitOptions(core, forceOpaque);

        if (_renderSurface is IAcceleratedRenderSurface glSurface
            && core is PsxAdapter psx
            && TryRenderPsxAcceleratedFrame(psx, glSurface, blitOptions, renderStart))
        {
            return;
        }

        ReadOnlySpan<byte> src;
        int w;
        int h;
        int srcStride;
        if (core is DariusGaidenAdapter)
        {
            w = publishedWidth;
            h = publishedHeight;
            srcStride = publishedStride;
            src = _presentSnapshotBuffer.AsSpan(0, srcStride * h);
        }
        else if (ShouldSnapshotFrameBufferForPresentation(core))
        {
            bool lockTaken = false;
            int lockTimeoutMs = GetPresentationCoreLockTimeoutMs(core);
            try
            {
                if (lockTimeoutMs >= 0)
                {
                    lockTaken = Monitor.TryEnter(_coreAudioLock, lockTimeoutMs);
                    if (!lockTaken)
                        return;
                }
                else
                {
                    Monitor.Enter(_coreAudioLock, ref lockTaken);
                }

                src = core.GetFrameBuffer(out w, out h, out srcStride);
                int byteCount = Math.Min(src.Length, Math.Max(0, srcStride) * Math.Max(0, h));
                if (_presentSnapshotBuffer.Length < byteCount)
                    _presentSnapshotBuffer = new byte[byteCount];
                src.Slice(0, byteCount).CopyTo(_presentSnapshotBuffer);
                src = _presentSnapshotBuffer.AsSpan(0, byteCount);
            }
            finally
            {
                if (lockTaken)
                    Monitor.Exit(_coreAudioLock);
            }
        }
        else
        {
            src = core.GetFrameBuffer(out w, out h, out srcStride);
        }

        if (src.IsEmpty || srcStride <= 0 || w <= 0 || h <= 0)
        {
            if (TraceUiPresent)
                Console.WriteLine($"[MainWindow] Present tick={_presentTickCounter}: EMPTY");
            return;
        }

        ReadOnlySpan<byte> presentSrc = src;
        int presentWidth = w;
        int presentHeight = h;
        int presentStride = srcStride;

        if (core is PceCdAdapter && h == 242)
        {
            const int pceCropTop = 11;
            const int pceCropBottom = 7;
            int croppedHeight = h - pceCropTop - pceCropBottom;
            if (croppedHeight > 0 && src.Length >= srcStride * h)
            {
                // Match Geargrafx desktop's default visible scanline range (11..234)
                // so PCE presentation comparisons use the same viewport.
                presentSrc = src.Slice(pceCropTop * srcStride, croppedHeight * srcStride);
                presentHeight = croppedHeight;
            }
        }

        if (core is not BatsugunAdapter)
        {
            presentSrc = ApplyTateRotation(
                presentSrc,
                presentWidth,
                presentHeight,
                presentStride,
                out presentWidth,
                out presentHeight,
                out presentStride);
        }

        EnsureBitmapFromCore(presentWidth, presentHeight);
        if (_renderSurface == null)
            return;

        if (!ApplyCoreAspectIfNeeded(core, presentWidth, presentHeight))
            SetPresentationTargetSize(presentWidth, presentHeight);

        if (FrameBufferTraceEnabled)
        {
            _presentedFrames++;
            Console.WriteLine($"[MainWindow] Present frame={_presentedFrames} size={presentWidth}x{presentHeight} stride={presentStride} bytes={presentSrc.Length}");
        }

        FrameBlitMetrics metrics = _renderSurface.Present(
            presentSrc,
            presentWidth,
            presentHeight,
            presentStride,
            blitOptions,
            TracePerf);
        PresentMachineRoomMiniEmulatorFrame(
            presentSrc,
            presentWidth,
            presentHeight,
            presentStride,
            blitOptions);

        if (TracePerf)
        {
            PerfHotspots.Add(PerfHotspot.UiLock, metrics.LockTicks);
            PerfHotspots.Add(PerfHotspot.UiBlit, metrics.BlitTicks);
        }

        if (_renderSurface is IAcceleratedRenderSurface acceleratedSurface && acceleratedSurface.ShouldFallbackToBitmap(out string fallbackReason))
        {
            Console.WriteLine($"[MainWindow] Accelerated fallback -> bitmap: {fallbackReason}");
            var bitmapSurface = new WriteableBitmapRenderSurface();
            if (_renderSurface is IDisposable disposableRenderSurface)
                disposableRenderSurface.Dispose();
            else
                _renderSurface.Reset();
            _renderSurface = bitmapSurface;
            _renderBackendFallbackReason = fallbackReason;
            EnsureDesktopRenderViewAttached();
            UpdateRenderBackendUi();
            UpdatePresentationLayout();
            _renderSurface.Present(
                presentSrc,
                presentWidth,
                presentHeight,
                presentStride,
                blitOptions,
                TracePerf);
        }

        // VIKTIGT: tvinga repaint
        if (_renderSurface is not IAcceleratedRenderSurface)
            _renderSurface.View.InvalidateVisual();

        // Log presentation info
        if (TraceUiPresent)
            Console.WriteLine($"[MainWindow] Present WxH={presentWidth}x{presentHeight} stride={presentStride} forceOpaque={forceOpaque}");

        if (!_earlyMagentaReported && _earlyMagentaTimer.IsRunning)
        {
            _earlyMagentaReported = true;
            _earlyMagentaTimer.Stop();
            if (TraceUiPresent)
                Console.WriteLine($"[MainWindow] Early magenta ready after {_earlyMagentaTimer.Elapsed.TotalMilliseconds:0.0} ms");
        }

        MaybeStartCrtPowerIntro();

        if (TraceUiProfile)
        {
            _uiProfileRenderTicks += Stopwatch.GetTimestamp() - renderStart;
            Interlocked.Increment(ref _uiProfilePresentCount);
            long now = Stopwatch.GetTimestamp();
            long previous = Interlocked.Exchange(ref _uiProfileLastPresentTicks, now);
            if (previous != 0)
            {
                long gap = now - previous;
                long maximum;
                do
                {
                    maximum = Interlocked.Read(ref _uiProfileMaxPresentGapTicks);
                    if (gap <= maximum) break;
                } while (Interlocked.CompareExchange(ref _uiProfileMaxPresentGapTicks, gap, maximum) != maximum);
            }
        }
    }

    private ReadOnlySpan<byte> ApplyTateRotation(
        ReadOnlySpan<byte> source,
        int width,
        int height,
        int srcStride,
        out int rotatedWidth,
        out int rotatedHeight,
        out int rotatedStride)
    {
        rotatedWidth = width;
        rotatedHeight = height;
        rotatedStride = srcStride;

        if (_tateRotation == TateRotation.Off || source.IsEmpty || width <= 0 || height <= 0)
            return source;

        const int bytesPerPixel = 4;
        int sourceRowBytes = width * bytesPerPixel;
        long sourceBytesNeeded = ((long)(height - 1) * srcStride) + sourceRowBytes;
        if (srcStride < sourceRowBytes || sourceBytesNeeded > source.Length)
            return source;

        rotatedWidth = height;
        rotatedHeight = width;
        rotatedStride = rotatedWidth * bytesPerPixel;
        long rotatedBytesNeeded = (long)rotatedStride * rotatedHeight;
        if (rotatedBytesNeeded <= 0 || rotatedBytesNeeded > int.MaxValue)
        {
            rotatedWidth = width;
            rotatedHeight = height;
            rotatedStride = srcStride;
            return source;
        }

        int rotatedLength = (int)rotatedBytesNeeded;
        if (_tateFrameBuffer.Length < rotatedLength)
            _tateFrameBuffer = new byte[rotatedLength];

        Span<byte> destination = _tateFrameBuffer.AsSpan(0, rotatedLength);
        for (int y = 0; y < height; y++)
        {
            int srcRow = y * srcStride;
            for (int x = 0; x < width; x++)
            {
                int dstX;
                int dstY;
                if (_tateRotation == TateRotation.Clockwise)
                {
                    dstX = height - 1 - y;
                    dstY = x;
                }
                else
                {
                    dstX = y;
                    dstY = width - 1 - x;
                }

                int srcOffset = srcRow + (x * bytesPerPixel);
                int dstOffset = (dstY * rotatedStride) + (dstX * bytesPerPixel);
                source.Slice(srcOffset, bytesPerPixel).CopyTo(destination.Slice(dstOffset, bytesPerPixel));
            }
        }

        return destination;
    }

    private bool TryRenderPsxAcceleratedFrame(PsxAdapter psx, IAcceleratedRenderSurface acceleratedSurface, in FrameBlitOptions options, long renderStart)
    {
        if (!psx.TrySwapPresentationBuffer(ref _glSwapPresentBuffer, out int width, out int height, out int srcStride, out double presentationWidth, out double presentationHeight, out PsxAdapter.PresentationFrameInfo frameInfo))
            return false;

        EnsureBitmapFromCore(width, height);
        if (_renderSurface != acceleratedSurface)
            return false;

        ApplyPresentationSize(
            presentationWidth > 0 ? presentationWidth : Math.Round(height * (4.0 / 3.0)),
            presentationHeight > 0 ? presentationHeight : height);

        if (FrameBufferTraceEnabled)
        {
            _presentedFrames++;
            Console.WriteLine($"[MainWindow] Present frame={_presentedFrames} size={width}x{height} stride={srcStride} bytes={srcStride * height} glswap=1");
        }

        _psxInterlaceReconstructor.TryApplyInPlace(
            _glSwapPresentBuffer.AsSpan(0, Math.Min(_glSwapPresentBuffer.Length, srcStride * height)),
            width,
            height,
            srcStride,
            frameInfo);
        FrameBlitOptions presentOptions = options.ApplyAdvancedPixelFilter
            ? options with { AdvancedFilterProfile = AdvancedPixelFilterProfile.PsxTextSafe }
            : options;
        acceleratedSurface.SetInterlaceBlend(false, -1);

        FrameBlitMetrics metrics = acceleratedSurface.Present(
            _glSwapPresentBuffer.AsSpan(0, Math.Min(_glSwapPresentBuffer.Length, srcStride * height)),
            width,
            height,
            srcStride,
            presentOptions,
            TracePerf);
        PresentMachineRoomMiniEmulatorFrame(
            _glSwapPresentBuffer.AsSpan(0, Math.Min(_glSwapPresentBuffer.Length, srcStride * height)),
            width,
            height,
            srcStride,
            presentOptions);

        if (TracePerf)
        {
            PerfHotspots.Add(PerfHotspot.UiLock, metrics.LockTicks);
            PerfHotspots.Add(PerfHotspot.UiBlit, metrics.BlitTicks);
        }

        if (acceleratedSurface.ShouldFallbackToBitmap(out string fallbackReason))
        {
            Console.WriteLine($"[MainWindow] Accelerated fallback -> bitmap: {fallbackReason}");
            var bitmapSurface = new WriteableBitmapRenderSurface();
            if (_renderSurface is IDisposable disposableRenderSurface)
                disposableRenderSurface.Dispose();
            else
                _renderSurface.Reset();
            _renderSurface = bitmapSurface;
            _renderBackendFallbackReason = fallbackReason;
            EnsureDesktopRenderViewAttached();
            UpdateRenderBackendUi();
            UpdatePresentationLayout();
            _renderSurface.Present(
                _glSwapPresentBuffer,
                width,
                height,
                srcStride,
                presentOptions,
                TracePerf);
        }

        if (TraceUiPresent)
            Console.WriteLine($"[MainWindow] Present WxH={width}x{height} stride={srcStride} glswap=1");

        if (!_earlyMagentaReported && _earlyMagentaTimer.IsRunning)
        {
            _earlyMagentaReported = true;
            _earlyMagentaTimer.Stop();
            if (TraceUiPresent)
                Console.WriteLine($"[MainWindow] Early magenta ready after {_earlyMagentaTimer.Elapsed.TotalMilliseconds:0.0} ms");
        }

        MaybeStartCrtPowerIntro();

        if (TraceUiProfile)
            _uiProfileRenderTicks += Stopwatch.GetTimestamp() - renderStart;

        return true;
    }

    private FrameBlitOptions CreateCurrentFrameBlitOptions(IEmulatorCore core, bool forceOpaque)
    {
        bool applyScanlines = _crtScanlinesEnabled;
        bool useSafeRgbaUpload =
            core is McsArcadeAdapter
            || core is Pgm2Adapter
            || core is KovPgmAdapter
            || core is NeoGeoAdapter
            || core is OutZoneAdapter
            || core is BatsugunAdapter
            || core is DariusGaidenAdapter
            || core is TaitoF2ThunderFoxAdapter
            || core is BoogwingAdapter
            || core is ArkanoidAdapter
            || core is EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter
            || core is EutherDrive.Core.Arcade.Technos.XainSleenaAdapter;
        bool forceSharpPixels = core is EutherDrive.Core.Arcade.System32.System32Adapter
            || core is EutherDrive.Core.Arcade.DataEast.Hshavoc.HshavocAdapter
            || core is Deco32Adapter
            || core is BoogwingAdapter;
        bool sharpPixels = _sharpPixelsEnabled || forceSharpPixels;
        bool applyAdvancedPixelFilter = sharpPixels && _advancedPixelFilterEnabled && !forceSharpPixels;
        int scanlineStrength = ClampPercent(_crtScanlineStrengthPercent);
        int scanlineDarkenFactor = 256 - ((scanlineStrength * 256) / 100);
        return new FrameBlitOptions(
            SharpPixels: sharpPixels,
            ForceOpaque: forceOpaque,
            ApplyScanlines: applyScanlines,
            ApplyAdvancedPixelFilter: applyAdvancedPixelFilter,
            UseSafeRgbaUpload: useSafeRgbaUpload,
            ScanlineDarkenFactor: scanlineDarkenFactor);
    }

    private void ApplyPresentationSize(double targetWidth, double targetHeight)
    {
        if (targetWidth <= 0 || targetHeight <= 0)
            return;

        SetPresentationTargetSize(targetWidth, targetHeight);
    }

    private void SetPresentationTargetSize(double targetWidth, double targetHeight)
    {
        if (targetWidth <= 0 || targetHeight <= 0)
            return;

        if (Math.Abs(_presentationTargetWidth - targetWidth) <= 0.5
            && Math.Abs(_presentationTargetHeight - targetHeight) <= 0.5)
        {
            return;
        }

        _presentationTargetWidth = targetWidth;
        _presentationTargetHeight = targetHeight;
        UpdatePresentationLayout();
    }

    private void UpdatePresentationLayout()
    {
        if (ScreenGrid == null || ScreenSurfaceHost == null)
            return;

        double targetWidth = _presentationTargetWidth > 0
            ? _presentationTargetWidth
            : (_lastPresentedWidth > 0 ? _lastPresentedWidth : 320);
        double targetHeight = _presentationTargetHeight > 0
            ? _presentationTargetHeight
            : (_lastPresentedHeight > 0 ? _lastPresentedHeight : 224);
        if (targetWidth <= 0 || targetHeight <= 0)
            return;

        if (UsesNativeDesktopPresentationLayout()
            && InputSurface?.Bounds is Rect bounds
            && bounds.Width > 1
            && bounds.Height > 1)
        {
            double scale = Math.Min(bounds.Width / targetWidth, bounds.Height / targetHeight);
            if (double.IsFinite(scale) && scale > 0)
            {
                targetWidth = Math.Max(1, Math.Round(targetWidth * scale));
                targetHeight = Math.Max(1, Math.Round(targetHeight * scale));
            }
        }

        ApplyPresentationLayoutSize(targetWidth, targetHeight);
        UpdateDetachedNativeOverlayBounds();
        if (UsesDetachedNativeOverlayHost())
            Dispatcher.UIThread.Post(UpdateDetachedNativeOverlayBounds, DispatcherPriority.Loaded);
        UpdateBackdropDecorLayout();
    }

    private void UpdateDetachedNativeOverlayBounds()
    {
        if (!UsesDetachedNativeOverlayHost()
            || _renderSurface?.View is not Control view
            || NativeScreenOverlayHost == null
            || ScreenSurfaceHost == null)
        {
            _detachedNativeOverlayBoundsValid = false;
            return;
        }

        Point? topLeft = ScreenSurfaceHost.TranslatePoint(new Point(0, 0), NativeScreenOverlayHost);
        Point? bottomRight = ScreenSurfaceHost.TranslatePoint(
            new Point(ScreenSurfaceHost.Bounds.Width, ScreenSurfaceHost.Bounds.Height),
            NativeScreenOverlayHost);

        if (topLeft is null || bottomRight is null)
        {
            if (!_detachedNativeOverlayBoundsValid)
                view.IsVisible = false;
            return;
        }

        double width = Math.Max(0, bottomRight.Value.X - topLeft.Value.X);
        double height = Math.Max(0, bottomRight.Value.Y - topLeft.Value.Y);
        if (width < 1 || height < 1)
        {
            if (!_detachedNativeOverlayBoundsValid)
                view.IsVisible = false;
            return;
        }

        _detachedNativeOverlayBoundsValid = true;
        view.IsVisible = true;
        Canvas.SetLeft(view, topLeft.Value.X);
        Canvas.SetTop(view, topLeft.Value.Y);
        view.Width = width;
        view.Height = height;
    }

    private void ApplyPresentationLayoutSize(double targetWidth, double targetHeight)
    {
        if (Math.Abs(ScreenGrid.Width - targetWidth) > 0.5 || Math.Abs(ScreenGrid.Height - targetHeight) > 0.5)
        {
            ScreenGrid.Width = targetWidth;
            ScreenGrid.Height = targetHeight;
        }

        if (ScreenContentRoot != null
            && (Math.Abs(ScreenContentRoot.Width - targetWidth) > 0.5 || Math.Abs(ScreenContentRoot.Height - targetHeight) > 0.5))
        {
            ScreenContentRoot.Width = targetWidth;
            ScreenContentRoot.Height = targetHeight;
        }

        if (Math.Abs(ScreenSurfaceHost.Width - targetWidth) > 0.5 || Math.Abs(ScreenSurfaceHost.Height - targetHeight) > 0.5)
        {
            ScreenSurfaceHost.Width = targetWidth;
            ScreenSurfaceHost.Height = targetHeight;
        }

        if (CrtPowerIntroFlash != null
            && (Math.Abs(CrtPowerIntroFlash.Width - targetWidth) > 0.5 || Math.Abs(CrtPowerIntroFlash.Height - targetHeight) > 0.5))
        {
            CrtPowerIntroFlash.Width = targetWidth;
            CrtPowerIntroFlash.Height = targetHeight;
        }
    }

    private void OnSkinChanged(object? sender, SkinChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ApplyWindowTransparencyForSkin(e.NewSkin);
            UpdateRootBackdropForSkin();
            UpdateBackdropDecorForSkin();
            UpdateBackdropDecorLayout();
            UpdateEmbossTextureForSkin();
            UpdateReliefFramesForSkin();
            UpdateMetalSheenForSkin();
            UpdateLiquidChromeForSkin();
        });
    }

    private void ApplyWindowTransparencyForSkin(ApaSkin skin)
    {
        if (skin.Effects.UseTransparency)
        {
            TransparencyLevelHint =
            [
                WindowTransparencyLevel.Transparent
            ];
            TransparencyBackgroundFallback = Brushes.Transparent;
            Background = Brushes.Transparent;
            SystemDecorations = SystemDecorations.None;
            ExtendClientAreaToDecorationsHint = false;
            ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.NoChrome;
            ExtendClientAreaTitleBarHeightHint = -1;
            Dispatcher.UIThread.Post(ReportActualTransparencyLevel, DispatcherPriority.Loaded);
            return;
        }

        TransparencyLevelHint =
        [
            WindowTransparencyLevel.None
        ];
        TransparencyBackgroundFallback = new SolidColorBrush(ParseSkinColorOrDefault(skin.Colors.Background, "#091119"));
        Background = null;
        SystemDecorations = SystemDecorations.Full;
        ExtendClientAreaToDecorationsHint = false;
        ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.Default;
        ExtendClientAreaTitleBarHeightHint = -1;
    }

    private void UpdateRootBackdropForSkin()
    {
        ApaSkin skin = SkinManager.Instance.CurrentSkin;
        bool transparentWindow = skin.Effects.UseTransparency;

        if (RootBackgroundLayer != null)
            RootBackgroundLayer.IsVisible = !transparentWindow;

        if (RootFxLeft != null)
            RootFxLeft.IsVisible = !transparentWindow;

        if (RootFxRight != null)
            RootFxRight.IsVisible = !transparentWindow;
    }

    private void ReportActualTransparencyLevel()
    {
        WindowTransparencyLevel actualLevel = ActualTransparencyLevel;
        string message = $"Window transparency: {actualLevel}";
        Debug.WriteLine($"[EutherDrive.UI] {message}");
        Title = $"EutherDrive [{actualLevel}]";
        if (TransparencyStatusText != null)
            TransparencyStatusText.Text = message;
    }

    private void UpdateBackdropDecorForSkin()
    {
        ApaSkin skin = SkinManager.Instance.CurrentSkin;
        BackdropDecorMode mode = GetBackdropDecorMode(skin);

        if (mode == BackdropDecorMode.Swedish)
        {
            Color blue = Color.Parse("#006AA7");
            Color yellow = Color.Parse("#FECC00");

            if (skin.StyleOverrides.TryGetValue("flag_colors", out string? rawColors))
            {
                string[] parts = rawColors.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length >= 2)
                {
                    try
                    {
                        blue = Color.Parse(parts[0]);
                        yellow = Color.Parse(parts[1]);
                    }
                    catch
                    {
                    }
                }
            }

            var swedishColors = new Dictionary<string, Color>(StringComparer.Ordinal)
            {
                ["flag-blue"] = blue,
                ["flag-yellow"] = yellow
            };

            ApplyTaggedColors(LeftFlagHost, swedishColors);
            ApplyTaggedColors(RightFlagHost, swedishColors);
            ApplyTaggedColors(CenterHeraldryHost, swedishColors);
        }
        else if (mode == BackdropDecorMode.Jungle)
        {
            Color bark = TryGetSkinColor(skin, "jungle_bark_color", Color.Parse("#5A3D29"));
            Color leaf = TryGetSkinColor(skin, "jungle_leaf_color", Color.Parse("#437448"));
            Color moss = TryGetSkinColor(skin, "jungle_moss_color", Color.Parse("#89A95C"));
            Color vine = TryGetSkinColor(skin, "jungle_vine_color", Color.Parse("#294E33"));
            Color flower = TryGetSkinColor(skin, "jungle_flower_color", ParseSkinColorOrDefault(skin.Colors.AccentWarm, "#E2B56E"));
            Color gold = TryGetSkinColor(skin, "jungle_gold_color", ParseSkinColorOrDefault(skin.Colors.Text, "#EAD7A3"));
            Color mist = TryGetSkinColor(skin, "jungle_mist_color", Color.Parse("#8096A882"));

            var jungleColors = new Dictionary<string, Color>(StringComparer.Ordinal)
            {
                ["jungle-bark"] = bark,
                ["jungle-leaf"] = leaf,
                ["jungle-moss"] = moss,
                ["jungle-vine"] = vine,
                ["jungle-flower"] = flower,
                ["jungle-gold"] = gold,
                ["jungle-mist"] = mist
            };

            ApplyTaggedColors(LeftJungleHost, jungleColors);
            ApplyTaggedColors(RightJungleHost, jungleColors);
            ApplyTaggedColors(CenterJungleHost, jungleColors);
        }

        UpdateBackdropDecorLayout();
    }

    private void UpdateBackdropDecorLayout()
    {
        if (InputSurface == null
            || LeftFlagHost == null
            || RightFlagHost == null
            || CenterHeraldryHost == null
            || LeftJungleHost == null
            || RightJungleHost == null
            || CenterJungleHost == null)
        {
            return;
        }

        BackdropDecorMode mode = GetBackdropDecorMode(SkinManager.Instance.CurrentSkin);
        double availableWidth = InputSurface.Bounds.Width;
        double contentWidth = ScreenGrid?.Width ?? 0;
        double gutterWidth = Math.Floor(Math.Max(0, (availableWidth - contentWidth) * 0.5));
        double minGutterWidth = mode == BackdropDecorMode.Jungle ? 42 : 24;
        bool showSides = mode != BackdropDecorMode.None && gutterWidth >= minGutterWidth;
        double sideWidth = showSides ? gutterWidth : 0;

        LeftFlagHost.IsVisible = showSides && mode == BackdropDecorMode.Swedish;
        RightFlagHost.IsVisible = showSides && mode == BackdropDecorMode.Swedish;
        CenterHeraldryHost.IsVisible = mode == BackdropDecorMode.Swedish;
        LeftFlagHost.Width = mode == BackdropDecorMode.Swedish ? sideWidth : 0;
        RightFlagHost.Width = mode == BackdropDecorMode.Swedish ? sideWidth : 0;

        LeftJungleHost.IsVisible = showSides && mode == BackdropDecorMode.Jungle;
        RightJungleHost.IsVisible = showSides && mode == BackdropDecorMode.Jungle;
        CenterJungleHost.IsVisible = mode == BackdropDecorMode.Jungle;
        LeftJungleHost.Width = mode == BackdropDecorMode.Jungle ? sideWidth : 0;
        RightJungleHost.Width = mode == BackdropDecorMode.Jungle ? sideWidth : 0;
    }

    private static BackdropDecorMode GetBackdropDecorMode(ApaSkin skin)
    {
        if (skin.StyleOverrides.TryGetValue("backdrop_mode", out string? backdropMode)
            && !string.IsNullOrWhiteSpace(backdropMode))
        {
            if (string.Equals(backdropMode, "swedish", StringComparison.OrdinalIgnoreCase)
                || string.Equals(backdropMode, "viking", StringComparison.OrdinalIgnoreCase)
                || string.Equals(backdropMode, "nordic", StringComparison.OrdinalIgnoreCase))
            {
                return BackdropDecorMode.Swedish;
            }

            if (string.Equals(backdropMode, "jungle", StringComparison.OrdinalIgnoreCase)
                || string.Equals(backdropMode, "rainforest", StringComparison.OrdinalIgnoreCase)
                || string.Equals(backdropMode, "canopy", StringComparison.OrdinalIgnoreCase))
            {
                return BackdropDecorMode.Jungle;
            }
        }

        if (skin.StyleOverrides.TryGetValue("viking_mode", out string? vikingMode)
            && bool.TryParse(vikingMode, out bool swedishEnabled)
            && swedishEnabled)
        {
            return BackdropDecorMode.Swedish;
        }

        if (skin.StyleOverrides.TryGetValue("jungle_mode", out string? jungleMode)
            && bool.TryParse(jungleMode, out bool jungleEnabled)
            && jungleEnabled)
        {
            return BackdropDecorMode.Jungle;
        }

        if (string.Equals(skin.SkinName, "Svensk Viking", StringComparison.OrdinalIgnoreCase))
            return BackdropDecorMode.Swedish;

        if (string.Equals(skin.SkinName, "Rainforest Shrine", StringComparison.OrdinalIgnoreCase))
            return BackdropDecorMode.Jungle;

        return BackdropDecorMode.None;
    }

    private static void ApplyTaggedColors(Border? host, IReadOnlyDictionary<string, Color> colors)
    {
        if (host == null)
            return;

        ApplyTaggedColorsRecursive(host, colors);
    }

    private static void ApplyTaggedColorsRecursive(Control control, IReadOnlyDictionary<string, Color> colors)
    {
        if (control.Tag is string tag && colors.TryGetValue(tag, out Color color))
            SetControlFill(control, color);

        if (control is Decorator { Child: Control child })
        {
            ApplyTaggedColorsRecursive(child, colors);
            return;
        }

        if (control is Panel panel)
        {
            foreach (Control childControl in panel.Children.OfType<Control>())
                ApplyTaggedColorsRecursive(childControl, colors);
        }
    }

    private static void SetControlFill(Control control, Color color)
    {
        SolidColorBrush brush = new(color);

        switch (control)
        {
            case Border border:
                border.Background = brush;
                break;
            case Avalonia.Controls.Shapes.Shape shape:
                shape.Fill = brush;
                break;
        }
    }

    private void UpdateMetalSheenForSkin()
    {
        if (GlobalMetalSheenOverlay == null)
            return;

        ApaSkin skin = SkinManager.Instance.CurrentSkin;
        bool enabled = TryGetSkinBool(skin, "metal_sheen", defaultValue: false);
        GlobalMetalSheenOverlay.SheenEnabled = enabled;
        GlobalMetalSheenOverlay.IsVisible = enabled;

        if (!enabled)
            return;

        Color fallbackTint = ParseSkinColorOrDefault(skin.Colors.Text, "#E6EEF7");
        Color fallbackEdge = ParseSkinColorOrDefault(skin.Colors.StrokeBright, "#F6FAFF");

        GlobalMetalSheenOverlay.SheenOpacity = TryGetSkinDouble(skin, "metal_sheen_opacity", 0.16, 0.0, 1.0);
        GlobalMetalSheenOverlay.SheenAngleDegrees = TryGetSkinDouble(skin, "metal_sheen_angle", -24.0, -89.0, 89.0);
        GlobalMetalSheenOverlay.BandThickness = TryGetSkinDouble(skin, "metal_sheen_band_thickness", 0.14, 0.02, 0.45);
        GlobalMetalSheenOverlay.EdgeOpacity = TryGetSkinDouble(skin, "metal_sheen_edge_opacity", 0.12, 0.0, 1.0);
        GlobalMetalSheenOverlay.TintColor = TryGetSkinColor(skin, "metal_sheen_tint", fallbackTint);
        GlobalMetalSheenOverlay.EdgeColor = TryGetSkinColor(skin, "metal_sheen_edge_tint", fallbackEdge);
        GlobalMetalSheenOverlay.RivetsEnabled = TryGetSkinBool(skin, "metal_rivets", defaultValue: false);
        GlobalMetalSheenOverlay.RivetCount = (int)Math.Round(TryGetSkinDouble(skin, "metal_rivet_count", 6, 2, 24));
        GlobalMetalSheenOverlay.RivetRadius = TryGetSkinDouble(skin, "metal_rivet_radius", 4.0, 1.5, 20.0);
        GlobalMetalSheenOverlay.RivetInset = TryGetSkinDouble(skin, "metal_rivet_inset", 14.0, 4.0, 64.0);
        GlobalMetalSheenOverlay.RivetOpacity = TryGetSkinDouble(skin, "metal_rivet_opacity", 0.7, 0.0, 1.0);
        GlobalMetalSheenOverlay.RivetColor = TryGetSkinColor(skin, "metal_rivet_tint", fallbackTint);
    }

    private void UpdateEmbossTextureForSkin()
    {
        if (GlobalEmbossTextureOverlay == null)
            return;

        ApaSkin skin = SkinManager.Instance.CurrentSkin;
        bool enabled = TryGetSkinBool(skin, "emboss_texture", defaultValue: false)
            || GetBackdropDecorMode(skin) == BackdropDecorMode.Swedish;

        GlobalEmbossTextureOverlay.TextureEnabled = enabled;
        GlobalEmbossTextureOverlay.IsVisible = enabled;

        if (!enabled)
            return;

        GlobalEmbossTextureOverlay.TextureOpacity = TryGetSkinDouble(skin, "emboss_texture_opacity", 0.14, 0.0, 1.0);
        GlobalEmbossTextureOverlay.PatternScale = TryGetSkinDouble(skin, "emboss_texture_scale", 1.0, 0.4, 2.4);
        GlobalEmbossTextureOverlay.Depth = TryGetSkinDouble(skin, "emboss_texture_depth", 1.0, 0.3, 2.0);
        GlobalEmbossTextureOverlay.TintColor = TryGetSkinColor(skin, "emboss_texture_tint", ParseSkinColorOrDefault(skin.Colors.Panel, "#112A45"));
        GlobalEmbossTextureOverlay.HighlightColor = TryGetSkinColor(skin, "emboss_texture_highlight", ParseSkinColorOrDefault(skin.Colors.Text, "#F4D56A"));
        GlobalEmbossTextureOverlay.ShadowColor = TryGetSkinColor(skin, "emboss_texture_shadow", ParseSkinColorOrDefault(skin.Colors.BackgroundAlt, "#040607"));
        GlobalEmbossTextureOverlay.InvalidateVisual();
    }

    private void UpdateReliefFramesForSkin()
    {
        ApaSkin skin = SkinManager.Instance.CurrentSkin;
        bool enabled = TryGetSkinBool(skin, "relief_frames", defaultValue: false)
            || GetBackdropDecorMode(skin) == BackdropDecorMode.Swedish;
        double opacity = TryGetSkinDouble(skin, "relief_frames_opacity", 0.2, 0.0, 1.0);
        double scale = TryGetSkinDouble(skin, "relief_frames_scale", 1.0, 0.4, 2.2);
        Color highlight = TryGetSkinColor(skin, "relief_frames_highlight", ParseSkinColorOrDefault(skin.Colors.Text, "#D6B23A"));
        Color shadow = TryGetSkinColor(skin, "relief_frames_shadow", ParseSkinColorOrDefault(skin.Colors.BackgroundAlt, "#050607"));

        ApplyReliefFrame(TopChromeFrame, enabled, opacity, scale, highlight, shadow);
        ApplyReliefFrame(InfoPanel, enabled, opacity, scale, highlight, shadow);
        ApplyReliefFrame(ScreenBorder, enabled, opacity * 0.9, scale * 0.92, highlight, shadow);
    }

    private static void ApplyReliefFrame(
        EutherDrive.UI.Controls.LiquidChromeFrame? frame,
        bool enabled,
        double opacity,
        double scale,
        Color highlight,
        Color shadow)
    {
        if (frame == null)
            return;

        frame.ReliefEnabled = enabled;
        frame.ReliefOpacity = opacity;
        frame.ReliefScale = scale;
        frame.ReliefHighlightColor = highlight;
        frame.ReliefShadowColor = shadow;
        frame.InvalidateVisual();
    }

    private void UpdateLiquidChromeForSkin()
    {
        ApaSkin skin = SkinManager.Instance.CurrentSkin;
        bool enabled = TryGetSkinBool(skin, "liquid_chrome", defaultValue: false);
        double intensity = TryGetSkinDouble(skin, "liquid_chrome_intensity", 0.92, 0.0, 1.4);
        double warp = TryGetSkinDouble(skin, "liquid_chrome_warp", 1.0, 0.1, 2.5);
        int bandCount = (int)Math.Round(TryGetSkinDouble(skin, "liquid_chrome_bands", 6, 3, 12));
        double coolness = TryGetSkinDouble(skin, "liquid_chrome_coolness", 0.18, 0.0, 1.0);
        Color specular = TryGetSkinColor(skin, "liquid_chrome_specular", ParseSkinColorOrDefault(skin.Colors.Text, "#F8FBFF"));
        Color shadow = TryGetSkinColor(skin, "liquid_chrome_shadow", ParseSkinColorOrDefault(skin.Colors.BackgroundAlt, "#05080C"));
        Color defaultPanelBase = ParseSkinColorOrDefault(skin.Colors.Panel, "#1A212A");
        Color defaultScreenBase = ParseSkinColorOrDefault(skin.Colors.BackgroundAlt, "#0A0F14");
        Color topBase = TryGetSkinColor(skin, "top_frame_base_color", defaultPanelBase);
        Color infoBase = TryGetSkinColor(skin, "info_frame_base_color", defaultPanelBase);
        Color screenBase = TryGetSkinColor(skin, "screen_frame_base_color", defaultScreenBase);

        ApplyLiquidChromeFrame(TopChromeFrame, topBase, specular, shadow, enabled, intensity, warp, bandCount, coolness);
        ApplyLiquidChromeFrame(InfoPanel, infoBase, specular, shadow, enabled, intensity, warp, bandCount, coolness);
        ApplyLiquidChromeFrame(ScreenBorder, screenBase, specular, shadow, enabled, intensity, warp, bandCount, coolness);
    }

    private static void ApplyLiquidChromeFrame(
        EutherDrive.UI.Controls.LiquidChromeFrame? frame,
        Color baseColor,
        Color specular,
        Color shadow,
        bool enabled,
        double intensity,
        double warp,
        int bandCount,
        double coolness)
    {
        if (frame == null)
            return;

        frame.BaseColor = baseColor;
        frame.SpecularColor = specular;
        frame.ShadowColor = shadow;
        frame.ChromeEnabled = enabled;
        frame.ChromeIntensity = intensity;
        frame.ChromeWarp = warp;
        frame.ChromeBandCount = bandCount;
        frame.ChromeCoolness = coolness;
        frame.InvalidateVisual();
    }

    private static bool TryGetSkinBool(ApaSkin skin, string key, bool defaultValue)
    {
        if (skin.StyleOverrides.TryGetValue(key, out string? raw)
            && bool.TryParse(raw, out bool value))
        {
            return value;
        }

        return defaultValue;
    }

    private static double TryGetSkinDouble(ApaSkin skin, string key, double defaultValue, double min, double max)
    {
        if (skin.StyleOverrides.TryGetValue(key, out string? raw)
            && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
        {
            return Math.Clamp(value, min, max);
        }

        return defaultValue;
    }

    private static Color TryGetSkinColor(ApaSkin skin, string key, Color fallback)
    {
        if (skin.StyleOverrides.TryGetValue(key, out string? raw))
        {
            try
            {
                return Color.Parse(raw);
            }
            catch
            {
            }
        }

        return fallback;
    }

    private static Color ParseSkinColorOrDefault(string rawColor, string fallbackColor)
    {
        try
        {
            return Color.Parse(rawColor);
        }
        catch
        {
            return Color.Parse(fallbackColor);
        }
    }

    private bool UsesNativeDesktopPresentationLayout()
        => _renderSurface is VulkanRenderSurface or SdlNativeRenderSurface;

    private bool UsesDetachedNativeOverlayHost()
        => UsesNativeDesktopPresentationLayout() && NativeScreenOverlayHost != null;

    private bool ApplyCoreAspectIfNeeded(IEmulatorCore core, int width, int height)
    {
        if (ScreenGrid == null)
            return false;

        if (height <= 0)
            return false;

        if (core is PsxAdapter psx)
        {
            double targetWidth = Math.Round(height * (4.0 / 3.0));
            double targetHeight = height;
            if (psx.TryGetPresentationSize(out double adapterWidth, out double adapterHeight))
            {
                targetWidth = adapterWidth;
                targetHeight = adapterHeight;
            }
            ApplyPresentationSize(targetWidth, targetHeight);
            return true;
        }
        else if (core is N64Adapter)
        {
            // VI source pixels need not be square (e.g. 576x474 interlaced).
            ApplyNoDownscaleAspectPresentation(width, height,
                _tateRotation == TateRotation.Off ? 4.0 / 3.0 : 3.0 / 4.0);
            return true;
        }
        else if (core is ArkanoidAdapter)
        {
            ApplyNoDownscaleAspectPresentation(width, height, _tateRotation == TateRotation.Off ? 3.0 / 4.0 : 4.0 / 3.0);
            return true;
        }
        else if (core is BatsugunAdapter)
        {
            ApplyPresentationSize(Math.Round(height * BatsugunPresentationAspect), height);
            return true;
        }
        else if (UsesFourThreeArcadePhysicalAspectPresentation(core, width, height))
        {
            ApplyFourThreeArcadePhysicalPresentation(width, height);
            return true;
        }
        else if (core is Cps1DinoAdapter)
        {
            if (_tateRotation == TateRotation.Off)
                ApplyPresentationSize(Math.Round(height * (4.0 / 3.0)), height);
            else
                ApplyPresentationSize(width, Math.Round(width * (4.0 / 3.0)));
            return true;
        }

        return false;
    }

    private static bool UsesFourThreeArcadePhysicalAspectPresentation(IEmulatorCore core, int width, int height)
        => core is KovPgmAdapter ||
           core is Pgm2Adapter ||
           core is TaitoF2ThunderFoxAdapter ||
           core is DariusGaidenAdapter ||
           core is NeoGeoAdapter ||
           (core is McsArcadeAdapter && ((width == 448 && height == 224) || (width == 224 && height == 448)));

    private void ApplyFourThreeArcadePhysicalPresentation(int width, int height)
    {
        double aspect = _tateRotation == TateRotation.Off ? 4.0 / 3.0 : 3.0 / 4.0;
        ApplyNoDownscaleAspectPresentation(width, height, aspect);
    }

    private void ApplyNoDownscaleAspectPresentation(int width, int height, double aspect)
    {
        if (width <= 0 || height <= 0 || aspect <= 0)
            return;

        double sourceAspect = width / (double)height;
        if (sourceAspect > aspect)
            ApplyPresentationSize(width, Math.Round(width / aspect));
        else
            ApplyPresentationSize(Math.Round(height * aspect), height);
    }

    private void PresentPendingFrame()
    {
        // Keep ownership until rendering finishes. Releasing it at entry lets
        // the producer post a callback that the consumer then posts again.
        var core = _presentRequests.Take();
        try
        {
            if (core != null && ReferenceEquals(core, _core))
                RenderFrame(core);
        }
        finally
        {
            if (_presentRequests.Complete())
                PostPendingPresent();
        }
    }

    private bool ShouldUsePostedPsxAcceleratedPresenter(IEmulatorCore? core)
        => _renderSurface is IAcceleratedRenderSurface
            && core is PsxAdapter;

    private bool ShouldUsePostedFramePresenter(IEmulatorCore? core)
        => core is Pgm2Adapter
            || core is ArkanoidAdapter
            || core is DariusGaidenAdapter
            || core is TaitoF2ThunderFoxAdapter
            || core is EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter
            || ShouldUsePostedPsxAcceleratedPresenter(core);

    private static bool ShouldSnapshotFrameBufferForPresentation(IEmulatorCore core)
        => core is Pgm2Adapter
            || core is ArkanoidAdapter
            || core is TaitoF2ThunderFoxAdapter
            || core is EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter;

    private static int GetPresentationCoreLockTimeoutMs(IEmulatorCore core)
        => core is EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter
            ? 0
            : -1;

    private static bool ShouldUseNativeDesktopPsxPresenter(IEmulatorCore? core)
    {
        if (core is not PsxAdapter)
            return false;

        if (!OperatingSystem.IsLinux())
            return false;

        string? raw = Environment.GetEnvironmentVariable("EUTHERDRIVE_DESKTOP_NATIVE_PSX_VIDEO");
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        raw = raw.Trim();
        return raw == "1"
            || raw.Equals("true", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("on", StringComparison.OrdinalIgnoreCase);
    }

    private void QueuePresentFrameOnUi(IEmulatorCore core)
    {
        if (_presentRequests.Publish(core))
            PostPendingPresent();
    }

    private void PostPendingPresent()
    {
        // The emulation loop already paces production. A second delayed clock
        // can drift into the next core frame and accumulate stale callbacks.
        Dispatcher.UIThread.Post(_presentOnUiAction, DispatcherPriority.Render);
    }

    private void UpdatePadTypeFromUi()
    {
        int raw = SixButtonPadCheck?.IsChecked == true
            ? (int)PadType.SixButton
            : (int)PadType.ThreeButton;
        Volatile.Write(ref _padTypeRaw, raw);
        RefreshAutoFireUi();
    }

    private void StartEmuLoop()
    {
        if (_core == null)
            return;
        if (_emuRunning)
            return;

        _ymStopDumpIssued = false;
        int generation = unchecked(_emuLoopGeneration + 1);
        _emuLoopGeneration = generation;
        _emuRunning = true;
        Console.WriteLine($"[EmuLoop] Starting thread for core={_core.GetType().Name} gen={generation}");
        _emuThread = new Thread(() => EmuLoop(generation))
        {
            IsBackground = true,
            Name = "EmuLoop",
            Priority = ThreadPriority.AboveNormal
        };
        _emuThread.Start();
    }

    private void StopEmuLoop()
    {
        int stopGeneration = unchecked(_emuLoopGeneration + 1);
        _emuLoopGeneration = stopGeneration;
        _emuRunning = false;
        var thread = _emuThread;
        if (thread == null)
        {
            MaybeDumpMdYmStateOnStop("stop-no-thread");
            MaybeDumpSnesDspStateOnStop("stop-no-thread");
            return;
        }

        if (!thread.Join(1000))
        {
            Console.WriteLine("[EmuLoop] Join timed out, interrupting thread");
            thread.Interrupt();
            if (!thread.Join(1000))
                Console.WriteLine($"[EmuLoop] Thread still alive after interrupt oldGen={stopGeneration - 1}");
        }

        _emuThread = null;
        MaybeDumpMdYmStateOnStop("stop");
        MaybeDumpSnesDspStateOnStop("stop");
    }

    private bool _ymStopDumpIssued;
    private bool _dspStopDumpIssued;

    private void MaybeDumpMdYmStateOnStop(string reason)
    {
        string? dumpEnabled = Environment.GetEnvironmentVariable("EUTHERDRIVE_DUMP_YM_ON_STOP");
        string? detectEnabled = Environment.GetEnvironmentVariable("EUTHERDRIVE_DETECT_YM_STUCK");
        bool shouldDump =
            dumpEnabled == "1" ||
            string.Equals(dumpEnabled, "true", StringComparison.OrdinalIgnoreCase) ||
            detectEnabled == "1" ||
            string.Equals(detectEnabled, "true", StringComparison.OrdinalIgnoreCase);
        if (!shouldDump)
            return;
        if (_ymStopDumpIssued)
            return;
        if (_core is not MdTracerAdapter md)
            return;

        int recentWriteCount = 64;
        string? rawLimit = Environment.GetEnvironmentVariable("EUTHERDRIVE_DUMP_YM_ON_STOP_LIMIT");
        if (!string.IsNullOrWhiteSpace(rawLimit) && int.TryParse(rawLimit, out int parsed) && parsed > 0)
            recentWriteCount = parsed;

        _ymStopDumpIssued = true;
        Console.WriteLine($"[YM-DUMP-REQUEST] reason={reason} limit={recentWriteCount}");
        md.DumpYmDebugState(reason, recentWriteCount);
    }

    private void MaybeDumpSnesDspStateOnStop(string reason)
    {
        string? dumpEnabled = Environment.GetEnvironmentVariable("EUTHERDRIVE_DUMP_DSP1_ON_STOP");
        if (!(dumpEnabled == "1" || string.Equals(dumpEnabled, "true", StringComparison.OrdinalIgnoreCase)))
            return;
        if (_dspStopDumpIssued)
            return;
        if (_core is not SnesAdapter snes || snes.System?.ROM is not KSNES.ROM.ROM rom)
            return;

        int recentIoCount = 128;
        string? rawLimit = Environment.GetEnvironmentVariable("EUTHERDRIVE_DUMP_DSP1_ON_STOP_LIMIT");
        if (!string.IsNullOrWhiteSpace(rawLimit) && int.TryParse(rawLimit, out int parsed) && parsed > 0)
            recentIoCount = parsed;

        _dspStopDumpIssued = true;
        Console.WriteLine($"[DSP1-DUMP-REQUEST] reason={reason} limit={recentIoCount}");
        rom.DumpRecentDspIo(reason, recentIoCount);
    }

    private void EmuLoop(int generation)
    {
        Console.WriteLine($"[EmuLoop] Thread entered gen={generation}");
        double targetFps = GetLiveTargetFps();
        double ticksPerFrame = Stopwatch.Frequency / targetFps;
        double nextTick = Stopwatch.GetTimestamp();
        _emuCapacityTicks = 0;
        _emuCapacityFrames = 0;
        Volatile.Write(ref _emuCapacityFps, 0.0);
        bool audioStartupPriming = AudioStartupPrimeUncapped && _audioEngine != null && !_audioPullMode && AudioTargetBufferedFrames > 0;
        long audioStartupPrimeUntilTicks = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 3.0);
        int uiHangFrames = 0;
        {
            string? raw = Environment.GetEnvironmentVariable("EUTHERDRIVE_UI_HANG_FRAMES");
            if (!string.IsNullOrWhiteSpace(raw))
                int.TryParse(raw.Trim(), out uiHangFrames);
        }
        bool uiHangDetectEnabled = uiHangFrames > 0;
        uint uiHangLastM68kPc = 0;
        ushort uiHangLastZ80Pc = 0;
        long uiHangLastCycles = 0;
        int uiHangStableFrames = 0;
        bool uiHangReported = false;
        int uiVideoHangFrames = 0;
        {
            string? raw = Environment.GetEnvironmentVariable("EUTHERDRIVE_UI_VIDEO_HANG_FRAMES");
            if (!string.IsNullOrWhiteSpace(raw))
                int.TryParse(raw.Trim(), out uiVideoHangFrames);
        }
        bool uiVideoHangDetectEnabled = uiVideoHangFrames > 0;
        int uiVideoTripwireFrames = 0;
        {
            string? raw = Environment.GetEnvironmentVariable("EUTHERDRIVE_UI_TRIPWIRE_VIDEO_FRAMES");
            if (!string.IsNullOrWhiteSpace(raw))
                int.TryParse(raw.Trim(), out uiVideoTripwireFrames);
        }
        bool uiVideoTripwireEnabled = uiVideoTripwireFrames > 0;
        uint uiVideoLastHash = 0;
        long uiVideoLastCycles = 0;
        int uiVideoStableFrames = 0;
        bool uiVideoHangReported = false;
        bool uiVideoTripwireReported = false;
        bool emuLoopFirstFrameLogged = false;
        long uiMdTraceFrame = 0;
        int uiMdTraceEvery = 1;
        {
            string? raw = Environment.GetEnvironmentVariable("EUTHERDRIVE_UI_MD_TRACE_EVERY");
            if (!string.IsNullOrWhiteSpace(raw) && int.TryParse(raw.Trim(), out int parsed) && parsed > 0)
                uiMdTraceEvery = parsed;
        }
        StreamWriter? uiMdTraceWriter = null;
        {
            string? tracePath = Environment.GetEnvironmentVariable("EUTHERDRIVE_UI_MD_TRACE_FILE");
            if (!string.IsNullOrWhiteSpace(tracePath))
            {
                string fullPath = Path.IsPathRooted(tracePath)
                    ? tracePath
                    : Path.Combine(Directory.GetCurrentDirectory(), tracePath);
                string? dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);
                uiMdTraceWriter = new StreamWriter(fullPath, append: false, Encoding.UTF8);
                uiMdTraceWriter.WriteLine(
                    "frame,m68k_pc,z80_pc,cycles,fb_hash,audio_buffered,irq_src,sr,irq_mask,pending_irq,bus_irq,irq_take,hreq,vreq,extreq,hint_en,vint_en,hreq_count,vreq_count,extreq_count,hack_count,vack_count,eack_count");
                uiMdTraceWriter.Flush();
                Console.WriteLine($"[UI-MD-TRACE] Writing per-frame trace to {fullPath} (every {uiMdTraceEvery} frame(s))");
            }
        }

        static uint ComputeFramebufferHash(ReadOnlySpan<byte> buffer)
        {
            const uint offset = 2166136261u;
            const uint prime = 16777619u;
            uint hash = offset;
            int step = buffer.Length >= 16384 ? 32 : 8;
            for (int i = 0; i < buffer.Length; i += step)
                hash = (hash ^ buffer[i]) * prime;
            return hash;
        }

        while (_emuRunning && generation == _emuLoopGeneration)
        {
            double currentTarget = GetLiveTargetFps();
            if (Math.Abs(currentTarget - targetFps) > 0.001)
            {
                targetFps = currentTarget;
                ticksPerFrame = Stopwatch.Frequency / targetFps;
            }

            double now = Stopwatch.GetTimestamp();
            var core = _core;
            if (core == null)
                continue;

            bool useSpeedLock = _speedLockEnabled;
            if (audioStartupPriming
                && _audioEngine != null
                && core is not EutherDrive.Core.Arcade.Konami.TmntAdapter
                && core is not McsArcadeAdapter
                && core is not BatsugunAdapter
                && core is not DariusGaidenAdapter
                && core is not Pgm2Adapter
                && core is not KovPgmAdapter)
            {
                int buffered = _audioEngine.BufferedFrames;
                if (buffered >= AudioTargetBufferedFrames || now >= audioStartupPrimeUntilTicks)
                {
                    audioStartupPriming = false;
                    nextTick = now;
                }
                else
                {
                    // Let emulation run uncapped briefly on cold start to fill audio queue.
                    useSpeedLock = false;
                }
            }

            if (useSpeedLock && now < nextTick)
            {
                int sleepMs = (int)((nextTick - now) * 1000 / Stopwatch.Frequency);
                if (sleepMs > 2)
                {
                    Thread.Sleep(sleepMs - 2);
                    // Spin-wait for last ~2ms for better accuracy
                    while (Stopwatch.GetTimestamp() < nextTick)
                    {
                        Thread.Sleep(0); // Yield
                    }
                }
                else
                {
                    // Spin-wait for short intervals
                    while (Stopwatch.GetTimestamp() < nextTick)
                    {
                        Thread.Sleep(0); // Yield
                    }
                }
                continue;
            }

            if (useSpeedLock)
            {
                if (now - nextTick > ticksPerFrame * 4)
                    nextTick = now;
                nextTick += ticksPerFrame;
            }

            long frameWorkStart = Stopwatch.GetTimestamp();
            bool countFrameCounterDelta = !ShouldCountRunFrameAsSingleProducedFrame(core);
            long? frameCounterBefore = countFrameCounterDelta ? TryGetProducedVideoFrameCounter(core) : null;
            int producedFrames = frameCounterBefore.HasValue ? 0 : 1;
            try
            {
                lock (_coreAudioLock)
                {
                    ApplyInputToCore(core);
                    long runStart = TraceUiProfile ? Stopwatch.GetTimestamp() : 0;
                    core.RunFrame();
                    if (core is DariusGaidenAdapter)
                    {
                        var frame = core.GetFrameBuffer(out int width, out int height, out int stride);
                        _publishedDariusFrame.Publish(core, frame, width, height, stride,
                            TryGetCoreFrameCounter(core) ?? 0);
                    }
                    if (TraceUiProfile)
                        _uiProfileRunFrameTicks += Stopwatch.GetTimestamp() - runStart;
                    if (countFrameCounterDelta && frameCounterBefore.HasValue && TryGetProducedVideoFrameCounter(core) is long frameCounterAfter)
                    {
                        long delta = frameCounterAfter - frameCounterBefore.Value;
                        producedFrames = delta > 0 && delta <= int.MaxValue ? (int)delta : 0;
                    }

                    long audioStart = TraceUiProfile ? Stopwatch.GetTimestamp() : 0;
                    GenerateAudioFromSystemCycles(core);
                    if (core is MdTracerAdapter mdAudioAdapter)
                        TopUpMdAudioIfLow(mdAudioAdapter);
                    else if (core is SmsGgAdapter smsAudioAdapter)
                        TopUpSmsGgAudioIfLow(smsAudioAdapter);
                    if (core is ArkanoidAdapter || core is SnesAdapter || core is PceCdAdapter || core is GbaAdapter || core is GbAdapter || core is NesAdapter || core is PsxAdapter || core is N64Adapter || core is SegaCdAdapter || core is McsArcadeAdapter || core is BatsugunAdapter || core is DariusGaidenAdapter || core is Pgm2Adapter || core is KovPgmAdapter || core is NeoGeoAdapter || core is OutZoneAdapter || core is TaitoF2ThunderFoxAdapter || core is BoogwingAdapter || core is EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter || core is EutherDrive.Core.Arcade.Technos.XainSleenaAdapter || core is Cps1DinoAdapter || core is EutherDrive.Core.Arcade.Cps2.Cps2DdsomAdapter || core is EutherDrive.Core.Arcade.System32.System32Adapter || core is Deco32Adapter || core is EutherDrive.Core.Arcade.Konami.TmntAdapter)
                    {
                        var audio = core.GetAudioBuffer(out int rate, out int channels);
                        if (!audio.IsEmpty && rate == AudioSampleRate && channels == AudioChannels)
                        {
                            if (_audioEngine != null && !_audioPullMode)
                            {
                                if (core is EutherDrive.Core.Arcade.System32.System32Adapter
                                    || core is ArkanoidAdapter
                                    || core is McsArcadeAdapter
                                    || core is BatsugunAdapter
                                    || core is DariusGaidenAdapter
                                    || core is Pgm2Adapter
                                    || core is KovPgmAdapter
                                    || core is NeoGeoAdapter
                                    || core is OutZoneAdapter
                                    || core is TaitoF2ThunderFoxAdapter
                                    || core is BoogwingAdapter
                                    || core is EutherDrive.Core.Arcade.Vegas.GauntletDarkLegacyAdapter
                                    || core is EutherDrive.Core.Arcade.Technos.XainSleenaAdapter
                                    || core is Deco32Adapter)
                                {
                                    _audioEngine.Submit(audio);
                                }
                                else if (core is EutherDrive.Core.Arcade.Konami.TmntAdapter)
                                {
                                    int audioFrames = audio.Length / channels;
                                    int highWater = Math.Min(
                                        AudioTargetBufferedFrames + AudioEngineBatchFrames * 2,
                                        Math.Max(AudioEngineBatchFrames, AudioEngineBufferFrames - audioFrames - AudioEngineBatchFrames));
                                    while (_emuRunning && generation == _emuLoopGeneration && _audioEngine.BufferedFrames > highWater)
                                        Thread.Sleep(1);
                                    _audioEngine.Submit(audio);
                                }
                                else
                                {
                                    int buffered = _audioEngine.BufferedFrames;
                                    int lowWater = Math.Max(AudioEngineBatchFrames * 8, AudioTargetBufferedFrames / 2);
                                    int highWater = Math.Max(lowWater + AudioEngineBatchFrames * 8, (AudioTargetBufferedFrames * 95) / 100);
                                    if (buffered <= lowWater)
                                        _snesAudioFillEnabled = true;
                                    else if (buffered >= highWater)
                                        _snesAudioFillEnabled = false;

                                    if (_snesAudioFillEnabled)
                                        _audioEngine.Submit(audio);
                                }
                            }
                            else if (_audioPullMode)
                            {
                                EnqueueSnesAudio(audio);
                            }
                        }
                        else if (!audio.IsEmpty && !_audioFormatMismatchLogged)
                        {
                            _audioFormatMismatchLogged = true;
                            Console.WriteLine(
                                $"[Audio] Dropping {core.GetType().Name} audio: core={rate}Hz/{channels}ch " +
                                $"engine={AudioSampleRate}Hz/{AudioChannels}ch samples={audio.Length}");
                        }
                    }
                    if (TraceUiProfile)
                        _uiProfileAudioTicks += Stopwatch.GetTimestamp() - audioStart;
                }

                if (ShouldUsePostedFramePresenter(core))
                    QueuePresentFrameOnUi(core);

                if (!emuLoopFirstFrameLogged)
                {
                    emuLoopFirstFrameLogged = true;
                    long frame = -1;
                    if (TryGetCoreFrameCounter(core) is long coreFrame)
                        frame = coreFrame;
                    Console.WriteLine($"[EmuLoop] First frame completed (frame={frame})");
                }

                if (core is MdTracerAdapter mdCore)
                {
                    uint m68kPc = mdCore.GetM68kPc();
                    ushort z80Pc = mdCore.GetZ80Pc();
                    long cycles = mdCore.GetSystemCycles();
                    uint? hashForTrace = null;

                    if (uiHangDetectEnabled && !uiHangReported)
                    {
                        if (m68kPc == uiHangLastM68kPc && z80Pc == uiHangLastZ80Pc && cycles == uiHangLastCycles)
                        {
                            uiHangStableFrames++;
                        }
                        else
                        {
                            uiHangStableFrames = 0;
                            uiHangLastM68kPc = m68kPc;
                            uiHangLastZ80Pc = z80Pc;
                            uiHangLastCycles = cycles;
                        }

                        if (uiHangStableFrames >= uiHangFrames)
                        {
                            uiHangReported = true;
                            string logsDir = Path.Combine(Directory.GetCurrentDirectory(), "logs");
                            Directory.CreateDirectory(logsDir);
                            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
                            string ppmPath = Path.Combine(logsDir, $"ui_hang_{stamp}.ppm");
                            mdCore.DumpFrameBufferToPpm(ppmPath);
                            Console.Error.WriteLine(
                                $"[UI-HANG] stableFrames={uiHangStableFrames} m68k=0x{m68kPc:X6} z80=0x{z80Pc:X4} cycles={cycles} dump='{ppmPath}'");
                        }
                    }

                    bool needVideoStallCheck =
                        uiVideoHangDetectEnabled || uiVideoTripwireEnabled;
                    if (needVideoStallCheck && (!uiVideoHangReported || !uiVideoTripwireReported))
                    {
                        var fb = mdCore.GetFrameBuffer(out _, out _, out _);
                        uint hash = ComputeFramebufferHash(fb);
                        hashForTrace = hash;
                        bool videoStalled = hash == uiVideoLastHash;
                        bool emuAdvanced = cycles != uiVideoLastCycles;
                        if (videoStalled && emuAdvanced)
                        {
                            uiVideoStableFrames++;
                        }
                        else
                        {
                            uiVideoStableFrames = 0;
                        }
                        uiVideoLastHash = hash;
                        uiVideoLastCycles = cycles;

                        if (uiVideoHangDetectEnabled && !uiVideoHangReported && uiVideoStableFrames >= uiVideoHangFrames)
                        {
                            uiVideoHangReported = true;
                            string logsDir = Path.Combine(Directory.GetCurrentDirectory(), "logs");
                            Directory.CreateDirectory(logsDir);
                            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
                            string ppmPath = Path.Combine(logsDir, $"ui_video_hang_{stamp}.ppm");
                            mdCore.DumpFrameBufferToPpm(ppmPath);
                            Console.Error.WriteLine(
                                $"[UI-VIDEO-HANG] stableFrames={uiVideoStableFrames} hash=0x{hash:X8} m68k=0x{m68kPc:X6} z80=0x{z80Pc:X4} cycles={cycles} dump='{ppmPath}'");
                        }

                        if (uiVideoTripwireEnabled && !uiVideoTripwireReported && uiVideoStableFrames >= uiVideoTripwireFrames)
                        {
                            uiVideoTripwireReported = true;
                            string logsDir = Path.Combine(Directory.GetCurrentDirectory(), "logs");
                            Directory.CreateDirectory(logsDir);
                            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
                            string ppmPath = Path.Combine(logsDir, $"ui_tripwire_video_{stamp}.ppm");
                            string txtPath = Path.Combine(logsDir, $"ui_tripwire_video_{stamp}.txt");
                            mdCore.DumpFrameBufferToPpm(ppmPath);
                            string snapshot = mdCore.BuildMainTripwireSnapshot();
                            File.WriteAllText(txtPath,
                                $"stableFrames={uiVideoStableFrames} hash=0x{hash:X8}\n{snapshot}\n");
                            Console.Error.WriteLine(
                                $"[UI-TRIPWIRE] stableFrames={uiVideoStableFrames} hash=0x{hash:X8} dump='{ppmPath}' snap='{txtPath}' {snapshot}");
                        }
                    }

                    if (uiMdTraceWriter != null && ((uiMdTraceFrame % uiMdTraceEvery) == 0))
                    {
                        uint fbHash = hashForTrace ?? ComputeFramebufferHash(mdCore.GetFrameBuffer(out _, out _, out _));
                        int audioBuffered = _audioEngine?.BufferedFrames ?? -1;
                        MdTracerAdapter.MainInterruptDebugState irq = mdCore.GetMainInterruptDebugState();
                        string irqSrc = irq.UsingM68kEmu
                            ? "m68kemu"
                            : (irq.M68kEmuConfigured && !irq.M68kEmuReady ? "m68kemu_unready_fallback_legacy" : "legacy");
                        uiMdTraceWriter.WriteLine(
                            $"{uiMdTraceFrame},0x{m68kPc:X6},0x{z80Pc:X4},{cycles},0x{fbHash:X8},{audioBuffered}," +
                            $"{irqSrc},0x{irq.Sr:X4},{irq.InterruptMask},{irq.PendingInterruptLevel},{irq.BusInterruptLevel}," +
                            $"{(irq.WillTakeInterrupt ? 1 : 0)},{(irq.HintReq ? 1 : 0)},{(irq.VintReq ? 1 : 0)},{(irq.ExtReq ? 1 : 0)}," +
                            $"{(irq.HintEnabled ? 1 : 0)},{(irq.VintEnabled ? 1 : 0)}," +
                            $"{irq.HintReqCount},{irq.VintReqCount},{irq.ExtReqCount},{irq.HintAckCount},{irq.VintAckCount},{irq.ExtAckCount}");
                    }
                    uiMdTraceFrame++;
                }

                long submitStart = TraceUiProfile ? Stopwatch.GetTimestamp() : 0;
                if (AudioCatchupEnabled && _audioEngine != null && !_audioPullMode)
                    CatchUpAudio(core);
                if (TraceUiProfile)
                    _uiProfileSubmitTicks += Stopwatch.GetTimestamp() - submitStart;

                // Framebuffer analyzer for debugging
                if (core is MdTracerAdapter adapter && adapter.FbAnalyzer.Enabled)
                {
                    adapter.FbAnalyzer.AnalyzeFrame();
                    Console.Error.Flush(); // Ensure output is visible immediately
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[EmuLoop] RunFrame exception: " + ex);
                if (generation == _emuLoopGeneration)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        StatusText.Text = $"EmuLoop failed: {ex.GetType().Name}: {ex.Message}";
                    });
                    _emuRunning = false;
                }
                break;
            }

            if (useSpeedLock && producedFrames > 1)
                nextTick += ticksPerFrame * (producedFrames - 1);

            ProducePsgForFrame();
            SubmitAudio();
            long frameWorkTicks = Stopwatch.GetTimestamp() - frameWorkStart;
            if (ShouldFloorCapacityTimingToTarget(core))
                frameWorkTicks = Math.Max(frameWorkTicks, (long)Math.Ceiling(ticksPerFrame * Math.Max(1, producedFrames)));
            TrackEmuCapacityFrame(frameWorkTicks, producedFrames);

            // Track actual emu FPS
            _emuFpsFrames += producedFrames;
            long emuFpsNow = Stopwatch.GetTimestamp();
            if (_emuFpsLastTicks == 0)
                _emuFpsLastTicks = emuFpsNow;
            long emuFpsDelta = emuFpsNow - _emuFpsLastTicks;
            if (emuFpsDelta >= Stopwatch.Frequency)
            {
                double elapsed = emuFpsDelta / (double)Stopwatch.Frequency;
                double fps = _emuFpsFrames / elapsed;
                Volatile.Write(ref _emuActualFps, fps);
                _emuFpsFrames = 0;
                _emuFpsLastTicks = emuFpsNow;
                if (TraceSpeedLock || TraceSpeedLockErr)
                {
                    double liveTarget = GetLiveTargetFps();
                    (TraceSpeedLockErr ? Console.Error : Console.Out).WriteLine(
                        $"[SPEEDLOCK] target={liveTarget:0.###} emu={fps:0.###} ticksPerFrame={ticksPerFrame:0.###} lock={(_speedLockEnabled ? 1 : 0)} speed={_speedScale * 100:0.#}");
                }
                if (TraceUiProfile)
                {
                    double ticksPerSec = Stopwatch.Frequency;
                    double runMs = (_uiProfileRunFrameTicks / ticksPerSec) * 1000.0;
                    double audioMs = (_uiProfileAudioTicks / ticksPerSec) * 1000.0;
                    double submitMs = (_uiProfileSubmitTicks / ticksPerSec) * 1000.0;
                    double renderMs = (_uiProfileRenderTicks / ticksPerSec) * 1000.0;
                    long presents = Interlocked.Exchange(ref _uiProfilePresentCount, 0);
                    double presentGapMs = Interlocked.Exchange(ref _uiProfileMaxPresentGapTicks, 0) * 1000.0 / ticksPerSec;
                    Console.WriteLine(
                        $"[UI-PROFILE] fps={fps:0.###} run_ms={runMs:0.0} audio_ms={audioMs:0.0} submit_ms={submitMs:0.0} render_ms={renderMs:0.0} present_submit={presents} present_gap_max_ms={presentGapMs:0.0}");
                    _uiProfileRunFrameTicks = 0;
                    _uiProfileAudioTicks = 0;
                    _uiProfileSubmitTicks = 0;
                    _uiProfileRenderTicks = 0;
                }
            }

            if (TraceSysCycles && core is MdTracerAdapter adapterCycles)
            {
                long nowTicks = Stopwatch.GetTimestamp();
                if (_sysCycleLastLogTicks == 0)
                {
                    _sysCycleLastLogTicks = nowTicks;
                    _sysCycleLastValue = adapterCycles.GetSystemCycles();
                }
                else if (nowTicks - _sysCycleLastLogTicks >= Stopwatch.Frequency)
                {
                    long current = adapterCycles.GetSystemCycles();
                    long delta = current - _sysCycleLastValue;
                    double seconds = (nowTicks - _sysCycleLastLogTicks) / (double)Stopwatch.Frequency;
                    double cyclesPerSecond = seconds > 0 ? (delta / seconds) : 0;
                    double expected = adapterCycles.GetM68kClockHz();
                    double ratio = expected > 0 ? cyclesPerSecond / expected : 0;
                    Console.WriteLine($"[SYS-CYCLES] cps={cyclesPerSecond:0} expected={expected:0} ratio={ratio:0.000}");
                    _sysCycleLastLogTicks = nowTicks;
                    _sysCycleLastValue = current;
                }
            }

            if (!_speedLockEnabled && (_emuFpsFrames % 60) == 0)
                Thread.Sleep(0);
        }

        uiMdTraceWriter?.Flush();
        uiMdTraceWriter?.Dispose();
        MaybeDumpMdYmStateOnStop("thread-exit");
        MaybeDumpSnesDspStateOnStop("thread-exit");
        Console.WriteLine($"[EmuLoop] Thread exiting gen={generation}");
    }

    private static bool ShouldCountRunFrameAsSingleProducedFrame(IEmulatorCore core)
        => core is McsArcadeAdapter
            or BatsugunAdapter;

    private static bool ShouldFloorCapacityTimingToTarget(IEmulatorCore core)
        => core is McsArcadeAdapter
            or BatsugunAdapter;

    private void TrackEmuCapacityFrame(long frameWorkTicks, int producedFrames)
    {
        if (frameWorkTicks <= 0)
            return;

        _emuCapacityTicks += frameWorkTicks;
        _emuCapacityFrames += Math.Max(0, producedFrames);

        if (_emuCapacityFrames < 30 && _emuCapacityTicks < Stopwatch.Frequency)
            return;

        double workSeconds = _emuCapacityTicks / (double)Stopwatch.Frequency;
        if (workSeconds > 0)
            Volatile.Write(ref _emuCapacityFps, _emuCapacityFrames / workSeconds);

        _emuCapacityTicks = 0;
        _emuCapacityFrames = 0;
    }

    private void CatchUpAudio(IEmulatorCore core)
    {
        if (_audioEngine == null || core is not MdTracerAdapter)
            return;
        // Never run extra emulation frames for audio catch-up on MD.
        // Running adapter.RunFrame() here changes simulation speed and can
        // make music/gameplay run too fast when buffer is below target.
        return;
    }


    private void PrimePullAudio()
    {
        if (!_audioPullMode)
            return;

        if (_core is MdTracerAdapter adapter)
        {
            lock (_coreAudioLock)
            {
                if (!_audioPullReady)
                    return;
                for (int i = 0; i < 3; i++)
                {
                    ApplyInputToCore(adapter);
                    adapter.RunFrame();
                    GenerateAudioFromSystemCycles(adapter);
                }
            }
            return;
        }

        if (_core is SmsGgAdapter smsAdapter)
        {
            lock (_coreAudioLock)
            {
                if (!_audioPullReady)
                    return;
                for (int i = 0; i < 3; i++)
                {
                    ApplyInputToCore(smsAdapter);
                    smsAdapter.RunFrame();
                    GenerateAudioFromSystemCycles(smsAdapter);
                }
            }
        }
    }

    private ReadOnlySpan<short> AudioPullProducer(int frames)
    {
        if (_core is MdTracerAdapter adapter)
        {
            lock (_coreAudioLock)
            {
                return adapter.GetAudioBufferForFrames(frames, out _, out _);
            }
        }
        if (_core is SmsGgAdapter smsAdapter)
        {
            lock (_coreAudioLock)
            {
                return smsAdapter.GetAudioBufferForFrames(frames, out _, out _);
            }
        }
        if (_core is SnesAdapter
            || _core is ArkanoidAdapter
            || _core is PceCdAdapter
            || _core is GbaAdapter
            || _core is GbAdapter
            || _core is N64Adapter
            || _core is SegaCdAdapter
            || _core is McsArcadeAdapter
            || _core is Pgm2Adapter
            || _core is KovPgmAdapter
            || _core is NeoGeoAdapter
            || _core is OutZoneAdapter
            || _core is TaitoF2ThunderFoxAdapter
            || _core is BoogwingAdapter
            || _core is EutherDrive.Core.Arcade.Technos.XainSleenaAdapter
            || _core is Cps1DinoAdapter
            || _core is EutherDrive.Core.Arcade.Cps2.Cps2DdsomAdapter
            || _core is EutherDrive.Core.Arcade.System32.System32Adapter
            || _core is Deco32Adapter
            || _core is EutherDrive.Core.Arcade.Konami.TmntAdapter)
            return DequeueSnesAudio(frames);
        return ReadOnlySpan<short>.Empty;
    }

    private void AppendPullAudio(ReadOnlySpan<short> audio)
    {
        if (audio.IsEmpty)
            return;

        int newSamples = _audioPullBufferedSamples + audio.Length;
        if (_audioPullBuffer.Length < newSamples)
        {
            int newSize = _audioPullBuffer.Length == 0 ? 4096 : _audioPullBuffer.Length;
            while (newSize < newSamples)
                newSize *= 2;
            var next = new short[newSize];
            if (_audioPullBufferedSamples > 0)
                Array.Copy(_audioPullBuffer, 0, next, 0, _audioPullBufferedSamples);
            _audioPullBuffer = next;
        }

        audio.CopyTo(_audioPullBuffer.AsSpan(_audioPullBufferedSamples));
        _audioPullBufferedSamples = newSamples;
    }

    private void GenerateAudioFromSystemCycles(IEmulatorCore core)
    {
        if (_audioEngine == null)
            return;

        if (core is SmsGgAdapter smsAdapter)
        {
            if (AudioClockFrame)
            {
                GenerateAudioForEmuFrame(smsAdapter, smsAdapter.GetTargetFps());
                return;
            }
            if (_audioPullMode)
                return;
            if (_audioTimedEnabled)
            {
                GenerateAudioFromWallClock(smsAdapter);
                return;
            }
            return;
        }

        if (core is not MdTracerAdapter adapter)
            return;

        if (AudioClockFrame)
        {
            GenerateAudioForEmuFrame(adapter, GetLiveTargetFps());
            return;
        }
        if (_audioPullMode)
            return;

        if (_audioTimedEnabled)
        {
            if (TraceUiAudio)
            {
                _audioDebugLastRatio = 0;
                _audioDebugLastDeltaCycles = 0;
            }
            GenerateAudioFromWallClock(adapter);
            return;
        }

        long currentCycles = adapter.GetSystemCycles();
        if (_audioLastSystemCycles == 0)
        {
            _audioLastSystemCycles = currentCycles;
            return;
        }

        long deltaCycles = currentCycles - _audioLastSystemCycles;
        if (deltaCycles <= 0)
            return;

        _audioLastSystemCycles = currentCycles;
        double cyclesPerSecond = adapter.GetM68kClockHz();
        if (cyclesPerSecond <= 0)
            return;
        double rateScale = 1.0;
        if (!_audioPullMode && AudioPllEnabled && _audioEngine != null && AudioTargetBufferedFrames > 0)
        {
            int buffered = _audioEngine.BufferedFrames;
            double error = (AudioTargetBufferedFrames - buffered) / (double)AudioTargetBufferedFrames;
            if (error > 1.0) error = 1.0;
            else if (error < -1.0) error = -1.0;
            rateScale = 1.0 + (error * AudioPllMax);
        }
        _audioFrameAccumulator += (deltaCycles * SystemCyclesScale) * AudioCyclesScale * rateScale * (AudioSampleRate / cyclesPerSecond);
        if (TraceUiAudio)
        {
            long now = Stopwatch.GetTimestamp();
            if (now - _audioDebugCycleLastTicks >= Stopwatch.Frequency)
            {
                _audioDebugCycleLastTicks = now;
                double expectedPerFrame = cyclesPerSecond / adapter.GetTargetFps();
                _audioDebugLastDeltaCycles = deltaCycles;
                _audioDebugLastRatio = expectedPerFrame > 0 ? (deltaCycles / expectedPerFrame) : 0;
            }
        }

        if (TraceAudioCycles && Stopwatch.GetTimestamp() - _audioCycleLogLastTicks > Stopwatch.Frequency)
        {
            _audioCycleLogLastTicks = Stopwatch.GetTimestamp();
            double expectedPerFrame = cyclesPerSecond / adapter.GetTargetFps();
            Console.WriteLine($"[AUDIO-CYCLES] deltaCycles={deltaCycles} expectedPerFrame={expectedPerFrame:F1} ratio={(deltaCycles / expectedPerFrame):F3}");
        }
        int frames = (int)_audioFrameAccumulator;
        if (frames <= 0)
            return;

        _audioFrameAccumulator -= frames;
        if (frames > AudioMaxFramesPerTick)
            frames = AudioMaxFramesPerTick;

        while (frames > 0)
        {
            int chunk = frames < AudioBufferChunkFrames ? frames : AudioBufferChunkFrames;
            var audio = adapter.GetAudioBufferForFrames(chunk, out int rate, out int channels);
            if (!audio.IsEmpty && rate == AudioSampleRate && channels == AudioChannels)
            {
                // Always submit to the ring buffer so audio is produced even in pull mode.
                _audioEngine.Submit(audio);
                frames -= chunk;
            }
            else
            {
                break;
            }
        }

        if (TraceAudioQueue && _audioEngine != null && Stopwatch.GetTimestamp() - _audioQueueLogLastTicks > Stopwatch.Frequency)
        {
            _audioQueueLogLastTicks = Stopwatch.GetTimestamp();
            Console.WriteLine(
                $"[AUDIO-QUEUE] buffered={_audioEngine.BufferedFrames} target={AudioTargetBufferedFrames} " +
                $"rateScale={rateScale:F4} acc={_audioFrameAccumulator:F2}");
        }
    }

    private void TopUpMdAudioIfLow(MdTracerAdapter adapter)
    {
        if (_audioEngine == null || _audioPullMode || _audioTimedEnabled || AudioClockFrame)
            return;
        if (AudioTargetBufferedFrames <= 0)
            return;

        int buffered = _audioEngine.BufferedFrames;
        int lowWater = Math.Max(AudioBufferChunkFrames * 2, AudioTargetBufferedFrames / 2);
        if (buffered >= lowWater)
            return;

        int needFrames = lowWater - buffered;
        if (needFrames <= 0)
            return;

        int safety = 0;
        while (needFrames > 0 && safety < 8)
        {
            int chunk = Math.Min(needFrames, AudioBufferChunkFrames);
            var audio = adapter.GetAudioBufferForFrames(chunk, out int rate, out int channels);
            if (audio.IsEmpty || rate != AudioSampleRate || channels != AudioChannels)
                break;
            _audioEngine.Submit(audio);
            needFrames -= chunk;
            safety++;
        }
    }

    private void TopUpSmsGgAudioIfLow(SmsGgAdapter adapter)
    {
        if (_audioEngine == null || _audioPullMode || _audioTimedEnabled || AudioClockFrame)
            return;
        if (AudioTargetBufferedFrames <= 0)
            return;

        int buffered = _audioEngine.BufferedFrames;
        int lowWater = Math.Max(AudioBufferChunkFrames * 2, AudioTargetBufferedFrames / 2);
        if (buffered >= lowWater)
            return;

        int needFrames = lowWater - buffered;
        if (needFrames <= 0)
            return;

        int safety = 0;
        while (needFrames > 0 && safety < 8)
        {
            int chunk = Math.Min(needFrames, AudioBufferChunkFrames);
            var audio = adapter.GetAudioBufferForFrames(chunk, out int rate, out int channels);
            if (audio.IsEmpty || rate != AudioSampleRate || channels != AudioChannels)
                break;
            _audioEngine.Submit(audio);
            needFrames -= chunk;
            safety++;
        }
    }

    private void GenerateAudioFromWallClock(MdTracerAdapter adapter)
    {
        if (_audioEngine == null)
            return;
        if (_audioPullMode)
            return;

        long now = Stopwatch.GetTimestamp();
        if (_audioLastTicks == 0)
        {
            _audioLastTicks = now;
            return;
        }

        double elapsed = (now - _audioLastTicks) / (double)Stopwatch.Frequency;
        _audioLastTicks = now;
        if (elapsed <= 0)
            return;

        // Clamp long gaps to avoid massive burst generation.
        const double maxElapsed = 0.25;
        if (elapsed > maxElapsed)
            elapsed = maxElapsed;

        int buffered = _audioEngine.BufferedFrames;
        if (buffered >= AudioTargetBufferedFrames)
            return;

        _audioFrameAccumulator += elapsed * AudioSampleRate;
        int frames = (int)_audioFrameAccumulator;
        if (frames <= 0)
            return;

        int needFrames = AudioTargetBufferedFrames - buffered;
        if (needFrames <= 0)
            return;
        if (frames > needFrames)
            frames = needFrames;

        _audioFrameAccumulator -= frames;
        if (frames > AudioMaxFramesPerTick)
            frames = AudioMaxFramesPerTick;
        if (frames > AudioTimedMaxFrames)
            frames = AudioTimedMaxFrames;

        while (frames > 0)
        {
            int chunk = frames < AudioBufferChunkFrames ? frames : AudioBufferChunkFrames;
            var audio = adapter.GetAudioBufferForFrames(chunk, out int rate, out int channels);
            if (!audio.IsEmpty && rate == AudioSampleRate && channels == AudioChannels)
            {
                _audioEngine.Submit(audio);
                frames -= chunk;
            }
            else
            {
                break;
            }
        }

        if (TraceAudioQueue && _audioEngine != null && Stopwatch.GetTimestamp() - _audioQueueLogLastTicks > Stopwatch.Frequency)
        {
            _audioQueueLogLastTicks = Stopwatch.GetTimestamp();
            Console.WriteLine(
                $"[AUDIO-QUEUE] buffered={_audioEngine.BufferedFrames} target={AudioTargetBufferedFrames} " +
                $"timed=1 acc={_audioFrameAccumulator:F2}");
        }
    }

    private void GenerateAudioFromWallClock(SmsGgAdapter adapter)
    {
        if (_audioEngine == null)
            return;
        if (_audioPullMode)
            return;

        long now = Stopwatch.GetTimestamp();
        if (_audioLastTicks == 0)
        {
            _audioLastTicks = now;
            return;
        }

        double elapsed = (now - _audioLastTicks) / (double)Stopwatch.Frequency;
        _audioLastTicks = now;
        if (elapsed <= 0)
            return;

        const double maxElapsed = 0.25;
        if (elapsed > maxElapsed)
            elapsed = maxElapsed;

        int buffered = _audioEngine.BufferedFrames;
        if (buffered >= AudioTargetBufferedFrames)
            return;

        _audioFrameAccumulator += elapsed * AudioSampleRate;
        int frames = (int)_audioFrameAccumulator;
        if (frames <= 0)
            return;

        int needFrames = AudioTargetBufferedFrames - buffered;
        if (needFrames <= 0)
            return;
        if (frames > needFrames)
            frames = needFrames;

        _audioFrameAccumulator -= frames;
        if (frames > AudioMaxFramesPerTick)
            frames = AudioMaxFramesPerTick;
        if (frames > AudioTimedMaxFrames)
            frames = AudioTimedMaxFrames;

        while (frames > 0)
        {
            int chunk = frames < AudioBufferChunkFrames ? frames : AudioBufferChunkFrames;
            var audio = adapter.GetAudioBufferForFrames(chunk, out int rate, out int channels);
            if (!audio.IsEmpty && rate == AudioSampleRate && channels == AudioChannels)
            {
                _audioEngine.Submit(audio);
                frames -= chunk;
            }
            else
            {
                break;
            }
        }
    }

    private void GenerateAudioForEmuFrame(MdTracerAdapter adapter, double targetFps)
    {
        if (_audioEngine == null || targetFps <= 0)
            return;

        double rateScale = 1.0;
        if (AudioPllEnabled && _audioEngine != null && AudioTargetBufferedFrames > 0)
        {
            int buffered = _audioEngine.BufferedFrames;
            double error = (AudioTargetBufferedFrames - buffered) / (double)AudioTargetBufferedFrames;
            if (error > 1.0) error = 1.0;
            else if (error < -1.0) error = -1.0;
            const double deadZone = 0.05;
            if (Math.Abs(error) >= deadZone)
                rateScale = 1.0 + (error * AudioPllMax);
        }

        double framesPerEmuFrame = (AudioSampleRate / targetFps) * rateScale;
        _audioDrivenAccumulator += framesPerEmuFrame;
        int frames = (int)_audioDrivenAccumulator;
        if (frames <= 0)
            return;

        _audioDrivenAccumulator -= frames;
        if (frames > AudioMaxFramesPerTick)
            frames = AudioMaxFramesPerTick;

        while (frames > 0)
        {
            int chunk = frames < AudioBufferChunkFrames ? frames : AudioBufferChunkFrames;
            var audio = adapter.GetAudioBufferForFrames(chunk, out int rate, out int channels);
            if (!audio.IsEmpty && rate == AudioSampleRate && channels == AudioChannels)
            {
                _audioEngine.Submit(audio);
                frames -= chunk;
            }
            else
            {
                break;
            }
        }
    }

    private void GenerateAudioForEmuFrame(SmsGgAdapter adapter, double targetFps)
    {
        if (_audioEngine == null || targetFps <= 0)
            return;

        double rateScale = 1.0;
        if (AudioPllEnabled && _audioEngine != null && AudioTargetBufferedFrames > 0)
        {
            int buffered = _audioEngine.BufferedFrames;
            double error = (AudioTargetBufferedFrames - buffered) / (double)AudioTargetBufferedFrames;
            if (error > 1.0) error = 1.0;
            else if (error < -1.0) error = -1.0;
            const double deadZone = 0.05;
            if (Math.Abs(error) >= deadZone)
                rateScale = 1.0 + (error * AudioPllMax);
        }

        double framesPerEmuFrame = (AudioSampleRate / targetFps) * rateScale;
        _audioDrivenAccumulator += framesPerEmuFrame;
        int frames = (int)_audioDrivenAccumulator;
        if (frames <= 0)
            return;

        _audioDrivenAccumulator -= frames;
        if (frames > AudioMaxFramesPerTick)
            frames = AudioMaxFramesPerTick;

        while (frames > 0)
        {
            int chunk = frames < AudioBufferChunkFrames ? frames : AudioBufferChunkFrames;
            var audio = adapter.GetAudioBufferForFrames(chunk, out int rate, out int channels);
            if (!audio.IsEmpty && rate == AudioSampleRate && channels == AudioChannels)
            {
                _audioEngine.Submit(audio);
                frames -= chunk;
            }
            else
            {
                break;
            }
        }
    }

    private static double GetAudioCyclesScale()
    {
        string? raw = Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_CYCLES_SCALE");
        if (!string.IsNullOrWhiteSpace(raw)
            && double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double value)
            && value > 0)
        {
            return value;
        }
        return 1.0;
    }

    private static double GetSystemCyclesScale()
    {
        string? raw = Environment.GetEnvironmentVariable("EUTHERDRIVE_SYSTEM_CYCLES_SCALE");
        if (!string.IsNullOrWhiteSpace(raw)
            && double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double value)
            && value > 0)
        {
            return value;
        }
        // Default: no scaling unless explicitly overridden.
        return 1.0;
    }

    private static int ParseAudioSampleRate()
    {
        string? raw = Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_OUTPUT_HZ");
        if (!string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int value)
            && value >= 22050
            && value <= 192000)
        {
            return value;
        }

        return 44100;
    }

    private static int GetAudioTargetBufferedFrames()
    {
        string? raw = Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_TARGET_MS");
        if (!string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int ms)
            && ms > 0)
        {
            return (int)(AudioSampleRate * (ms / 1000.0));
        }
        // Default ~200ms target buffer for steadier audio under load.
        return (int)(AudioSampleRate * 0.20);
    }

    private static int GetAudioMaxCatchupFramesPerTick()
    {
        string? raw = Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_CATCHUP_FRAMES");
        if (!string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int value)
            && value > 0)
        {
            return value;
        }
        // Default cap to avoid runaway catch-up.
        return 32;
    }

    private static double GetAudioPllMax()
    {
        string? raw = Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_PLL_MAX");
        if (!string.IsNullOrWhiteSpace(raw)
            && double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double value)
            && value > 0)
        {
            return value;
        }
        // Default ±0.3% rate correction.
        return 0.003;
    }

    private static int GetAudioEngineBufferFrames()
    {
        string? raw = Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_BUFFER_FRAMES");
        if (!string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int value)
            && value > 0)
        {
            return value;
        }
        return 16384;
    }

    private static int GetAudioEngineBatchFrames()
    {
        string? raw = Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_BATCH_FRAMES");
        if (!string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int value)
            && value > 0)
        {
            return value;
        }
        return 256;
    }

    private static int GetAudioPullMaxFrames()
    {
        string? raw = Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_PULL_MAX_FRAMES");
        if (!string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int value)
            && value > 0)
        {
            return value;
        }
        return 2048;
    }

    private static int GetAudioTimedMaxFrames()
    {
        string? raw = Environment.GetEnvironmentVariable("EUTHERDRIVE_AUDIO_TIMED_MAX_FRAMES");
        if (!string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int value)
            && value > 0)
        {
            return value;
        }
        return 1024;
    }

    // reserved

    private double GetLiveTargetFps()
    {
        if (_core is MdTracerAdapter adapter)
            return adapter.GetTargetFps() * _speedScale;
        if (_core is SmsGgAdapter sms)
            return sms.GetTargetFps() * _speedScale;
        if (_core is PsxAdapter psx)
            return psx.GetTargetFps() * _speedScale;
        if (_core is Cps1DinoAdapter cps1)
            return cps1.GetTargetFps() * _speedScale;
        if (_core is EutherDrive.Core.Arcade.Cps2.Cps2DdsomAdapter cps2)
            return cps2.GetTargetFps() * _speedScale;
        if (_core is Deco32Adapter deco32)
            return deco32.GetTargetFps() * _speedScale;
        if (_core is BoogwingAdapter boogwing)
            return boogwing.GetTargetFps() * _speedScale;
        if (_core is EutherDrive.Core.Arcade.Konami.TmntAdapter tmnt)
            return tmnt.GetTargetFps() * _speedScale;
        if (_core is Pgm2Adapter pgm2)
            return pgm2.GetTargetFps() * _speedScale;
        if (_core is NeoGeoAdapter neoGeo)
            return neoGeo.GetTargetFps() * _speedScale;
        if (_core is OutZoneAdapter outZone)
            return outZone.GetTargetFps() * _speedScale;
        if (_core is BatsugunAdapter batsugun)
            return batsugun.GetTargetFps() * _speedScale;
        if (_core is DariusGaidenAdapter dariusg)
            return dariusg.GetTargetFps() * _speedScale;
        return Volatile.Read(ref _emuTargetFps) * _speedScale;
    }

    private void UpdateUiPresentTimerCadence()
    {
        double targetFps = 60.0;
        if (!ShouldUsePostedPsxAcceleratedPresenter(_core)
            && (_core is PsxAdapter or Pgm2Adapter))
        {
            targetFps = GetLiveTargetFps();
        }

        if (!double.IsFinite(targetFps) || targetFps < 1.0)
            targetFps = 60.0;

        if (Math.Abs(_uiPresentTimerTargetFps - targetFps) < 0.01)
            return;

        _uiPresentTimerTargetFps = targetFps;
        double intervalMs = 1000.0 / targetFps;
        if (intervalMs < 5.0)
            intervalMs = 5.0;
        _timer.Interval = TimeSpan.FromMilliseconds(intervalMs);
    }

    private void StopHeartbeat()
    {
        if (_heartbeatTimer == null)
            return;

        _heartbeatTimer.Stop();
        _heartbeatTimer = null;
    }

    private unsafe void StartHeartbeat()
    {
        if (!_heartbeatEnabled || _heartbeatTimer != null || _renderSurface is not WriteableBitmapRenderSurface bitmapSurface || bitmapSurface.Bitmap == null)
            return;

        _heartbeatTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Render, (_, _) =>
        {
            if (_renderSurface is not WriteableBitmapRenderSurface activeSurface || activeSurface.Bitmap == null)
                return;

            using var fb = activeSurface.Bitmap.Lock();
            byte* pixel = (byte*)fb.Address.ToPointer();
            byte r = _heartbeatState ? (byte)0 : (byte)0xFF;
            byte g = _heartbeatState ? (byte)0xFF : (byte)0;
            byte b = (byte)(_heartbeatState ? 0 : 0xFF);
            pixel[0] = b;
            pixel[1] = g;
            pixel[2] = r;
            pixel[3] = 255;

            _heartbeatState = !_heartbeatState;
            _heartbeatTicks++;
            if ((_heartbeatTicks & 7) == 0)
                Console.WriteLine("[UI] Heartbeat tick " + _heartbeatTicks);

            _renderSurface?.View.InvalidateVisual();
        });
        _heartbeatTimer.Start();
    }

    private void StartRomLog()
    {
        if (!IsEnvEnabled("EUTHERDRIVE_TRACE_ROM_START") && !IsEnvEnabled("EUTHERDRIVE_TRACE_ALL"))
            return;

        string path = Path.Combine(Environment.CurrentDirectory, "rom_start.log");
        _romLogWriter?.Dispose();
        _romLogWriter = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            AutoFlush = true
        };

        _originalConsoleOut ??= Console.Out;
        Console.SetOut(new TeeTextWriter(_originalConsoleOut, _romLogWriter));
    }

    private sealed class TeeTextWriter : TextWriter
    {
        private readonly TextWriter _a;
        private readonly TextWriter _b;

        public TeeTextWriter(TextWriter a, TextWriter b)
        {
            _a = a;
            _b = b;
        }

        public override Encoding Encoding => _a.Encoding;

        public override void Write(char value)
        {
            _a.Write(value);
            _b.Write(value);
        }

        public override void Write(string? value)
        {
            _a.Write(value);
            _b.Write(value);
        }

        public override void WriteLine(string? value)
        {
            _a.WriteLine(value);
            _b.WriteLine(value);
        }

        public override void Flush()
        {
            _a.Flush();
            _b.Flush();
        }
    }

    private static bool IsEnvEnabled(string key)
    {
        var value = Environment.GetEnvironmentVariable(key);
        if (string.IsNullOrWhiteSpace(value))
            return false;

        value = value.Trim();
        return value == "1"
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || value.Equals("on", StringComparison.OrdinalIgnoreCase);
    }
}
