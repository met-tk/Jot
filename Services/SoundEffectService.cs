using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Journal.Services
{
    /// <summary>
    /// 预加载音效，在独立的 WinMM 输出通道上并发播放击键与保存铃声。
    /// </summary>
    public sealed class SoundEffectService : ISoundEffectService, IDisposable
    {
        private static SoundEffectService? _instance;
        public static SoundEffectService Instance => _instance ??= new SoundEffectService();

        [DllImport("winmm.dll", EntryPoint = "PlaySoundW", SetLastError = true)]
        private static extern bool PlaySound(byte[]? pszSound, IntPtr hmod, uint fdwSound);

        private const uint SND_ASYNC = 0x0001;
        private const uint SND_NODEFAULT = 0x0002;
        private const uint SND_MEMORY = 0x0004;

        // 每个 waveOut 句柄只提交一个缓冲区，避免连续按键在同一设备队列中等待。
        [DllImport("winmm.dll")]
        private static extern int waveOutOpen(out IntPtr hWaveOut, uint uDeviceID, ref WAVEFORMATEX lpFormat, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

        [DllImport("winmm.dll")]
        private static extern int waveOutPrepareHeader(IntPtr hWaveOut, IntPtr lpWaveHdr, uint uSize);

        [DllImport("winmm.dll")]
        private static extern int waveOutWrite(IntPtr hWaveOut, IntPtr lpWaveHdr, uint uSize);

        [DllImport("winmm.dll")]
        private static extern int waveOutUnprepareHeader(IntPtr hWaveOut, IntPtr lpWaveHdr, uint uSize);

        [DllImport("winmm.dll")]
        private static extern int waveOutReset(IntPtr hWaveOut);

        [DllImport("winmm.dll")]
        private static extern int waveOutClose(IntPtr hWaveOut);

        private const int WHDR_INQUEUE = 0x00000010;

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEHDR
        {
            public IntPtr lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        private const int WavHeaderSize = 44;
        private const int MaxKeyVoices = 6;

        // 由服务的 _lock 串行访问。设备持有 PCM 的独立副本，切换主题或音量不会改写在播数据。
        private sealed class WaveOutVoice : IDisposable
        {
            private static readonly int HeaderSize = Marshal.SizeOf<WAVEHDR>();
            private static readonly int FlagsOffset = (int)Marshal.OffsetOf<WAVEHDR>(nameof(WAVEHDR.dwFlags));
            private static readonly int LengthOffset = (int)Marshal.OffsetOf<WAVEHDR>(nameof(WAVEHDR.dwBufferLength));
            private readonly IntPtr _device;
            private IntPtr _buffer;
            private int _capacity;

            public WaveOutVoice(IntPtr device) => _device = device;

            public bool IsBusy => _buffer != IntPtr.Zero &&
                (Marshal.ReadInt32(_buffer, FlagsOffset) & WHDR_INQUEUE) != 0;

            public bool TryPlay(byte[] wav)
            {
                // 声道被重用时先收回正在播放的缓冲区，避免在尾音之后排队。
                if (IsBusy && waveOutReset(_device) != 0) return false;

                int length = wav.Length - WavHeaderSize;
                if (length > _capacity)
                {
                    if (!ReleaseBuffer()) return false;
                    _buffer = Marshal.AllocHGlobal(checked(HeaderSize + length));
                    var header = new WAVEHDR
                    {
                        lpData = _buffer + HeaderSize,
                        dwBufferLength = (uint)length
                    };
                    Marshal.StructureToPtr(header, _buffer, false);
                    if (waveOutPrepareHeader(_device, _buffer, (uint)HeaderSize) != 0)
                    {
                        Marshal.FreeHGlobal(_buffer);
                        _buffer = IntPtr.Zero;
                        return false;
                    }
                    _capacity = length;
                }

                Marshal.Copy(wav, WavHeaderSize, _buffer + HeaderSize, length);
                Marshal.WriteInt32(_buffer, LengthOffset, length);
                return waveOutWrite(_device, _buffer, (uint)HeaderSize) == 0;
            }

            private bool ReleaseBuffer()
            {
                if (_buffer == IntPtr.Zero) return true;
                if (waveOutUnprepareHeader(_device, _buffer, (uint)HeaderSize) != 0) return false;
                Marshal.FreeHGlobal(_buffer);
                _buffer = IntPtr.Zero;
                _capacity = 0;
                return true;
            }

            public void Dispose()
            {
                if (IsBusy) waveOutReset(_device);
                ReleaseBuffer();
                waveOutClose(_device);
            }
        }

        public bool IsEnabled { get; private set; } = true;
        public string CurrentTheme { get; private set; } = "Typewriter";
        public string CurrentSaveTheme { get; private set; } = "TypewriterBell";
        public double Volume { get; private set; } = 0.8;

        private readonly Dictionary<string, byte[]> _rawAudioTemplates = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _scaledAudioCache = new(StringComparer.Ordinal);
        private readonly Random _random = new();
        private readonly object _lock = new();
        private readonly List<WaveOutVoice> _keyVoices = new(MaxKeyVoices);
        private WaveOutVoice? _saveVoice;
        private byte[]? _fallbackAudio;
        private long _lastSavePlayTicks;
        private bool _isDisposed;

        // Fisher-Yates 防连续重复洗牌袋（Shuffle Bag）状态
        private readonly List<int> _clickShuffleBag = new(PcmAudioSynthesizer.ClickVariantCount);
        private readonly List<int> _specialShuffleBag = new(PcmAudioSynthesizer.SpecialVariantCount);
        private int _lastClickIndex = -1;
        private int _lastSpecialIndex = -1;

        public SoundEffectService()
        {
            var initialSettings = AppSettingsService.Instance.CurrentSettings;
            IsEnabled = initialSettings.IsSoundEnabled;
            CurrentTheme = string.IsNullOrWhiteSpace(initialSettings.SoundTheme) ? "Typewriter" : initialSettings.SoundTheme;
            CurrentSaveTheme = string.IsNullOrWhiteSpace(initialSettings.SaveSoundTheme) ? "TypewriterBell" : initialSettings.SaveSoundTheme;
            Volume = Math.Clamp(initialSettings.SoundVolume, 0.0, 1.0);

            LoadThemeTemplatesLocked(CurrentTheme, refreshScaled: false);
            LoadSaveTemplateLocked(CurrentSaveTheme, refreshScaled: false);
            RefreshScaledCacheLocked();
            InitializeVoices();
        }

        private void InitializeVoices()
        {
            var format = new WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = (ushort)PcmAudioSynthesizer.Channels,
                nSamplesPerSec = PcmAudioSynthesizer.SampleRate,
                nAvgBytesPerSec = PcmAudioSynthesizer.SampleRate * PcmAudioSynthesizer.Channels * PcmAudioSynthesizer.BitsPerSample / 8,
                nBlockAlign = PcmAudioSynthesizer.Channels * PcmAudioSynthesizer.BitsPerSample / 8,
                wBitsPerSample = (ushort)PcmAudioSynthesizer.BitsPerSample
            };

            for (int i = 0; i <= MaxKeyVoices; i++)
            {
                const uint WAVE_MAPPER = uint.MaxValue;
                if (waveOutOpen(out var device, WAVE_MAPPER, ref format, IntPtr.Zero, IntPtr.Zero, 0) != 0)
                    break;

                var voice = new WaveOutVoice(device);
                if (i == MaxKeyVoices) _saveVoice = voice;
                else _keyVoices.Add(voice);
            }
        }

        /// <summary>
        /// 从指定洗牌袋中抽取下一个不与上一次重复的变体索引（调用方需持有 _lock）
        /// </summary>
        private int NextNonRepeatingIndexLocked(List<int> bag, ref int lastIndex, int count)
        {
            if (count <= 1) return 0;

            if (bag.Count == 0)
            {
                for (int i = 0; i < count; i++)
                {
                    bag.Add(i);
                }

                // Fisher-Yates 随机洗牌
                for (int i = count - 1; i > 0; i--)
                {
                    int j = _random.Next(0, i + 1);
                    (bag[i], bag[j]) = (bag[j], bag[i]);
                }

                // 跨袋边界去重：若新洗牌袋即将弹出的首个元素与上一轮末尾相同，则与袋内前段元素交换
                if (bag[^1] == lastIndex)
                {
                    int swapIdx = _random.Next(0, count - 1);
                    (bag[^1], bag[swapIdx]) = (bag[swapIdx], bag[^1]);
                }
            }

            int next = bag[^1];
            bag.RemoveAt(bag.Count - 1);
            lastIndex = next;
            return next;
        }

        /// <summary>
        /// 极速播放按键敲击音效（支持 10 变体防连续重复随机洗牌）
        /// </summary>
        public void PlayKeyClick(bool isSpecialKey = false)
        {
            if (_isDisposed || !IsEnabled || Volume <= 0.001) return;

            lock (_lock)
            {
                string key;
                if (isSpecialKey)
                {
                    int sIdx = NextNonRepeatingIndexLocked(_specialShuffleBag, ref _lastSpecialIndex, PcmAudioSynthesizer.SpecialVariantCount);
                    key = sIdx == 0 ? "special" : $"special_{sIdx}";
                }
                else
                {
                    int cIdx = NextNonRepeatingIndexLocked(_clickShuffleBag, ref _lastClickIndex, PcmAudioSynthesizer.ClickVariantCount);
                    key = $"click_{cIdx}";
                }

                if (!_scaledAudioCache.ContainsKey(key))
                    key = isSpecialKey ? "special" : "click_0";
                PlayCachedLocked(key);
            }
        }

        public void PlayEnterKey()
        {
            lock (_lock)
            {
                PlayCachedLocked("enter");
            }
        }

        /// <summary>
        /// 播放手动保存专属提示音效（Ctrl+S 或点击保存按钮时触发）
        /// </summary>
        public void PlaySaveSound()
        {
            if (_isDisposed || !IsEnabled || Volume <= 0.001) return;
            if (string.IsNullOrWhiteSpace(CurrentSaveTheme) ||
                string.Equals(CurrentSaveTheme, "None", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            long now = DateTime.UtcNow.Ticks;
            if (now - Interlocked.Read(ref _lastSavePlayTicks) < 800_000) return;
            Interlocked.Exchange(ref _lastSavePlayTicks, now);

            lock (_lock)
            {
                PlayCachedLocked("save");
            }
        }

        private void PlayCachedLocked(string key)
        {
            if (_isDisposed || !IsEnabled || Volume <= 0.001 ||
                !_scaledAudioCache.TryGetValue(key, out var wav) || wav.Length <= WavHeaderSize)
                return;

            var voice = key == "save" ? _saveVoice : TakeKeyVoiceLocked();
            if (voice?.TryPlay(wav) == true) return;

            // 设备不可用时沿用 PlaySound。缩放缓存分配于固定对象堆，异步期间保留强引用。
            if (PlaySound(wav, IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT))
                _fallbackAudio = wav;
        }

        private WaveOutVoice? TakeKeyVoiceLocked()
        {
            if (_keyVoices.Count == 0) return null;
            // 按上次使用顺序排列。优先复用空闲声道，全部占用时只截断最早的余音。
            int index = _keyVoices.FindIndex(static voice => !voice.IsBusy);
            if (index < 0) index = 0;
            var voice = _keyVoices[index];
            _keyVoices.RemoveAt(index);
            _keyVoices.Add(voice);
            return voice;
        }

        public void SetTheme(string theme)
        {
            if (string.IsNullOrWhiteSpace(theme)) theme = "Typewriter";
            lock (_lock)
            {
                if (string.Equals(CurrentTheme, theme, StringComparison.Ordinal) && _rawAudioTemplates.ContainsKey("click_0"))
                {
                    return;
                }

                CurrentTheme = theme;
                LoadThemeTemplatesLocked(theme, refreshScaled: true);
            }
        }

        public void SetSaveTheme(string saveTheme)
        {
            if (string.IsNullOrWhiteSpace(saveTheme)) saveTheme = "TypewriterBell";
            lock (_lock)
            {
                if (string.Equals(CurrentSaveTheme, saveTheme, StringComparison.Ordinal) &&
                    (_rawAudioTemplates.ContainsKey("save") || string.Equals(saveTheme, "None", StringComparison.OrdinalIgnoreCase)))
                {
                    return;
                }

                CurrentSaveTheme = saveTheme;
                LoadSaveTemplateLocked(saveTheme, refreshScaled: true);
            }
        }

        public void SetVolume(double volume)
        {
            double clamped = Math.Clamp(volume, 0.0, 1.0);
            lock (_lock)
            {
                if (Math.Abs(Volume - clamped) < 0.0001 && _scaledAudioCache.Count > 0) return;
                Volume = clamped;
                RefreshScaledCacheLocked();
            }
        }

        public void SetEnabled(bool enabled)
        {
            IsEnabled = enabled;
        }

        private static string ResolveAudioDirectory(params string[] subPaths)
        {
            string baseDir = Path.Combine(AppContext.BaseDirectory, "Assets", "Audio");
            string candidate = Path.Combine(baseDir, Path.Combine(subPaths));
            if (Directory.Exists(candidate)) return candidate;

            try
            {
                string devCandidate = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Assets", "Audio", Path.Combine(subPaths)));
                if (Directory.Exists(devCandidate)) return devCandidate;
            }
            catch { }

            return candidate;
        }

        private static readonly int[] s_clickVariantCodes = { 0, 1, 2, 5, 6, 7, 8, 9, 10, 11 };

        private void LoadThemeTemplatesLocked(string theme, bool refreshScaled)
        {
            _clickShuffleBag.Clear();
            _specialShuffleBag.Clear();
            _lastClickIndex = -1;
            _lastSpecialIndex = -1;

            string themeDir = ResolveAudioDirectory(theme);
            double gain = Volume * Volume;

            for (int i = 0; i < PcmAudioSynthesizer.ClickVariantCount; i++)
            {
                string key = $"click_{i}";
                string fileName = $"click{i + 1}.wav";
                byte[] raw = LoadOrSynthesize(themeDir, fileName, theme, s_clickVariantCodes[i]);
                _rawAudioTemplates[key] = raw;
                if (refreshScaled) UpdateSingleScaledBufferLocked(key, raw, gain);
            }

            string[] specialKeys = { "special", "special_1", "special_2" };
            string[] specialFiles = { "special.wav", "special2.wav", "special3.wav" };
            int[] specialCodes = { 3, 12, 13 };
            for (int i = 0; i < specialKeys.Length; i++)
            {
                byte[] raw = LoadOrSynthesize(themeDir, specialFiles[i], theme, specialCodes[i]);
                _rawAudioTemplates[specialKeys[i]] = raw;
                if (refreshScaled) UpdateSingleScaledBufferLocked(specialKeys[i], raw, gain);
            }

            byte[] enterRaw = LoadOrSynthesize(themeDir, "enter.wav", theme, 4);
            _rawAudioTemplates["enter"] = enterRaw;
            if (refreshScaled) UpdateSingleScaledBufferLocked("enter", enterRaw, gain);
        }

        private void LoadSaveTemplateLocked(string saveTheme, bool refreshScaled)
        {
            if (string.IsNullOrWhiteSpace(saveTheme) || string.Equals(saveTheme, "None", StringComparison.OrdinalIgnoreCase))
            {
                _rawAudioTemplates.Remove("save");
                _scaledAudioCache.Remove("save");
                return;
            }

            byte[]? resolvedData = null;
            string saveDir = ResolveAudioDirectory("Save");
            string fullPath = Path.Combine(saveDir, $"{saveTheme}.wav");
            if (File.Exists(fullPath))
            {
                try
                {
                    byte[] data = File.ReadAllBytes(fullPath);
                    if (data.Length > 44)
                    {
                        resolvedData = data;
                    }
                }
                catch { }
            }

            resolvedData ??= PcmAudioSynthesizer.GenerateSaveSound(saveTheme);
            if (resolvedData.Length > 44)
            {
                _rawAudioTemplates["save"] = resolvedData;
                if (refreshScaled)
                {
                    UpdateSingleScaledBufferLocked("save", resolvedData, Volume * Volume);
                }
            }
            else
            {
                _rawAudioTemplates.Remove("save");
                _scaledAudioCache.Remove("save");
            }
        }

        private static byte[] LoadOrSynthesize(string dir, string file, string theme, int variant)
        {
            string fullPath = Path.Combine(dir, file);
            if (File.Exists(fullPath))
            {
                try
                {
                    byte[] data = File.ReadAllBytes(fullPath);
                    if (data.Length > 44) return data;
                }
                catch { }
            }

            return PcmAudioSynthesizer.Generate(theme, variant);
        }

        private void UpdateSingleScaledBufferLocked(string key, byte[] rawBytes, double gain)
        {
            _scaledAudioCache.TryGetValue(key, out byte[]? existingBuffer);
            if (ReferenceEquals(existingBuffer, _fallbackAudio)) existingBuffer = null;
            PcmAudioSynthesizer.ApplyVolumeInto(rawBytes, gain, ref existingBuffer);
            if (existingBuffer != null)
            {
                _scaledAudioCache[key] = existingBuffer;
            }
        }

        private void RefreshScaledCacheLocked()
        {
            double gain = Volume * Volume;
            foreach (var kvp in _rawAudioTemplates)
            {
                UpdateSingleScaledBufferLocked(kvp.Key, kvp.Value, gain);
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_isDisposed) return;
                _isDisposed = true;
                foreach (var voice in _keyVoices) voice.Dispose();
                _keyVoices.Clear();
                _saveVoice?.Dispose();
                _saveVoice = null;
                if (_fallbackAudio != null)
                {
                    PlaySound(null, IntPtr.Zero, 0);
                    _fallbackAudio = null;
                }
            }
        }
    }
}
