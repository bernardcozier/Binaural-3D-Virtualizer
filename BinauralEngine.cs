using System.Globalization;
using System.Reflection;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Binaural3DVirtualizer;

public sealed class HrirEntry
{
    public double AzimuthDeg { get; init; }
    public double ElevationDeg { get; init; }
    public float[] Left { get; init; } = Array.Empty<float>();
    public float[] Right { get; init; } = Array.Empty<float>();
}

public sealed class BinauralEngine : IDisposable
{
    public const double HeadRadius = 0.10;
    public const int SampleRate = 48000;

    private const int IrLength = 256;
    private const float IrPeakTarget = 1.0f; // 0.00 dB unit-peak normalization
    private const float IrSmooth = 0.004f;
    private const float GainSmooth = 0.005f;

    private sealed class SpatialSnapshot
    {
        public float[] LeftIr { get; init; } = Array.Empty<float>();
        public float[] RightIr { get; init; } = Array.Empty<float>();
        public float TargetGain { get; init; }
    }

    private sealed class ElevationRing
    {
        public double ElevationDeg { get; init; }
        public HrirEntry[] Entries { get; init; } = Array.Empty<HrirEntry>();
    }

    private readonly List<HrirEntry> _hrirDatabase = new();
    private ElevationRing[] _elevationRings = Array.Empty<ElevationRing>();
    private bool _usingMeasuredDataset;

    // UI-thread scratch buffers for bilinear ring interpolation
    private readonly float[] _ringLowL = new float[IrLength];
    private readonly float[] _ringLowR = new float[IrLength];
    private readonly float[] _ringHighL = new float[IrLength];
    private readonly float[] _ringHighR = new float[IrLength];
    private readonly float[] _workLeftIr = new float[IrLength];
    private readonly float[] _workRightIr = new float[IrLength];

    // Lock-free shared state between UI thread and audio callback
    private SpatialSnapshot _pendingSnapshot = new();
    private volatile float _masterVolume = 0.25f; // Matches MainForm default 25% (-12.04 dB)
    private volatile bool _loop = true;
    private volatile bool _isPlaying;
    private float[] _monoSource = Array.Empty<float>();
    private int _sourcePos;
    private int _sourceGeneration;

    // Audio-thread-only DSP state
    private readonly float[] _activeLeftIr = new float[IrLength];
    private readonly float[] _activeRightIr = new float[IrLength];
    private readonly float[] _delayLine = new float[IrLength];
    private int _delayIdx;
    private float _currentGain = 0.5f;

    // UI-thread position state
    private double _x;
    private double _y;
    private double _z = -0.60;

    private WaveOutEvent? _output;
    private BinauralSampleProvider? _sampleProvider;

    public bool UsingMeasuredDataset => _usingMeasuredDataset;
    public string DatasetStatus { get; private set; } = "Fallback analytical IR (no embedded HRIR .wav files found)";

    public BinauralEngine()
    {
        TryLoadEmbeddedHrir();
        UpdateSpatialTarget();

        var initial = Volatile.Read(ref _pendingSnapshot);
        Array.Copy(initial.LeftIr, _activeLeftIr, IrLength);
        Array.Copy(initial.RightIr, _activeRightIr, IrLength);
        _currentGain = initial.TargetGain;
    }

    public void TryLoadEmbeddedHrir()
    {
        _hrirDatabase.Clear();
        _elevationRings = Array.Empty<ElevationRing>();
        _usingMeasuredDataset = false;

        var assembly = Assembly.GetExecutingAssembly();
        var resourceNames = assembly.GetManifestResourceNames()
            .Where(n => n.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        bool hasNorthPole = false;
        bool hasSouthPole = false;

        foreach (var resName in resourceNames)
        {
            if (!TryExtractStem(resName, out string stem) ||
                !TryParseAngles(stem, out double az, out double el))
            {
                continue;
            }

            // Deduplicate redundant azimuth measurements at ±90° poles
            if (el >= 89.9)
            {
                if (hasNorthPole) continue;
                hasNorthPole = true;
            }
            else if (el <= -89.9)
            {
                if (hasSouthPole) continue;
                hasSouthPole = true;
            }

            using var stream = assembly.GetManifestResourceStream(resName);
            if (stream == null) continue;

            using var reader = new WaveFileReader(stream);
            ISampleProvider sp = reader.ToSampleProvider();
            if (sp.WaveFormat.SampleRate != SampleRate)
            {
                sp = new WdlResamplingSampleProvider(sp, SampleRate);
            }

            int channels = sp.WaveFormat.Channels;
            if (channels < 2) continue;

            var buffer = new float[channels * IrLength];
            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                int read = sp.Read(buffer, totalRead, buffer.Length - totalRead);
                if (read <= 0) break;
                totalRead += read;
            }

            int frames = totalRead / channels;
            if (frames <= 0) continue;

            var left = new float[IrLength];
            var right = new float[IrLength];
            int copyFrames = Math.Min(frames, IrLength);
            for (int i = 0; i < copyFrames; i++)
            {
                left[i] = buffer[i * channels];
                right[i] = buffer[i * channels + 1];
            }

            _hrirDatabase.Add(new HrirEntry
            {
                AzimuthDeg = NormalizeAzimuth(az),
                ElevationDeg = el,
                Left = left,
                Right = right
            });
        }

        if (_hrirDatabase.Count > 0)
        {
            // Global unit-peak normalization preserves natural L/R balance without +7.96 dB boost
            float maxAbs = 0f;
            foreach (var entry in _hrirDatabase)
            {
                for (int i = 0; i < IrLength; i++)
                {
                    float aL = Math.Abs(entry.Left[i]);
                    float aR = Math.Abs(entry.Right[i]);
                    if (aL > maxAbs) maxAbs = aL;
                    if (aR > maxAbs) maxAbs = aR;
                }
            }

            if (maxAbs > 1e-6f)
            {
                float scale = IrPeakTarget / maxAbs;
                foreach (var entry in _hrirDatabase)
                {
                    for (int i = 0; i < IrLength; i++)
                    {
                        entry.Left[i] *= scale;
                        entry.Right[i] *= scale;
                    }
                }
            }

            // Build sorted elevation rings once on load
            _elevationRings = _hrirDatabase
                .GroupBy(e => Math.Round(e.ElevationDeg, 1))
                .OrderBy(g => g.Key)
                .Select(g => new ElevationRing
                {
                    ElevationDeg = g.Key,
                    Entries = g.OrderBy(e => e.AzimuthDeg).ToArray()
                })
                .ToArray();

            _usingMeasuredDataset = true;
            DatasetStatus = $"SADIE II D1 loaded: {_hrirDatabase.Count} unique HRIRs ({_elevationRings.Length} rings, {IrLength} samples @ {SampleRate} Hz)";
        }
        else
        {
            DatasetStatus = "Fallback analytical IR (no embedded HRIR .wav files found)";
        }
    }

    public void LoadWav(string filePath)
    {
        using var reader = new AudioFileReader(filePath);
        ISampleProvider sp = reader;
        if (sp.WaveFormat.SampleRate != SampleRate)
        {
            sp = new WdlResamplingSampleProvider(sp, SampleRate);
        }

        int channels = sp.WaveFormat.Channels;
        var allSamples = new List<float>();
        var chunk = new float[SampleRate * channels];
        int read;
        while ((read = sp.Read(chunk, 0, chunk.Length)) > 0)
        {
            int frames = read / channels;
            for (int f = 0; f < frames; f++)
            {
                float sum = 0f;
                int baseIdx = f * channels;
                for (int c = 0; c < channels; c++)
                {
                    sum += chunk[baseIdx + c];
                }
                allSamples.Add(sum / channels);
            }
        }

        Volatile.Write(ref _monoSource, allSamples.ToArray());
        Volatile.Write(ref _sourcePos, 0);
        Interlocked.Increment(ref _sourceGeneration);
    }

    public void SetPosition(double x, double y, double z)
    {
        _x = x;
        _y = y;
        _z = z;
        UpdateSpatialTarget();
    }

    public void SetMasterVolume(float volume)
    {
        _masterVolume = Math.Clamp(volume, 0f, 1f);
    }

    public void SetLoop(bool loop)
    {
        _loop = loop;
    }

    public void Play()
    {
        if (_output == null)
        {
            _sampleProvider = new BinauralSampleProvider(this);
            _output = new WaveOutEvent { DesiredLatency = 80 };
            _output.Init(_sampleProvider);
        }

        _isPlaying = true;
        if (_output.PlaybackState != PlaybackState.Playing)
        {
            _output.Play();
        }
    }

    public void Stop()
    {
        _isPlaying = false;
        _output?.Stop();
    }

    private void UpdateSpatialTarget()
    {
        double d = Math.Sqrt(_x * _x + _y * _y + _z * _z);
        if (d < HeadRadius) d = HeadRadius;

        // Volume curve: 100% at d=0.10, 50% at d=1.00
        float targetGain = (float)(1.0 / (1.0 + (d - HeadRadius) / (1.0 - HeadRadius)));

        // Azimuth: 0° = front (+Z), +90° = right (+X), -90° = left (-X), ±180° = back (-Z)
        double azDeg = NormalizeAzimuth(Math.Atan2(_x, _z) * (180.0 / Math.PI));
        double horiz = Math.Sqrt(_x * _x + _z * _z);
        double elDeg = Math.Atan2(_y, horiz) * (180.0 / Math.PI);

        if (_usingMeasuredDataset && _elevationRings.Length > 0)
        {
            ElevationRing lowerRing = _elevationRings[0];
            ElevationRing upperRing = _elevationRings[^1];

            for (int r = 0; r < _elevationRings.Length; r++)
            {
                if (_elevationRings[r].ElevationDeg <= elDeg)
                    lowerRing = _elevationRings[r];
                if (_elevationRings[r].ElevationDeg >= elDeg)
                {
                    upperRing = _elevationRings[r];
                    break;
                }
            }

            SampleRingAzimuth(lowerRing.Entries, azDeg, _ringLowL, _ringLowR);

            if (Math.Abs(upperRing.ElevationDeg - lowerRing.ElevationDeg) < 1e-4)
            {
                Array.Copy(_ringLowL, _workLeftIr, IrLength);
                Array.Copy(_ringLowR, _workRightIr, IrLength);
            }
            else
            {
                SampleRingAzimuth(upperRing.Entries, azDeg, _ringHighL, _ringHighR);

                float tEl = (float)Math.Clamp(
                    (elDeg - lowerRing.ElevationDeg) / (upperRing.ElevationDeg - lowerRing.ElevationDeg),
                    0.0, 1.0);
                float invTEl = 1f - tEl;

                for (int i = 0; i < IrLength; i++)
                {
                    _workLeftIr[i] = _ringLowL[i] * invTEl + _ringHighL[i] * tEl;
                    _workRightIr[i] = _ringLowR[i] * invTEl + _ringHighR[i] * tEl;
                }
            }
        }
        else
        {
            BuildFallbackIr(_x / d, _workLeftIr, _workRightIr);
        }

        var snapshot = new SpatialSnapshot
        {
            LeftIr = (float[])_workLeftIr.Clone(),
            RightIr = (float[])_workRightIr.Clone(),
            TargetGain = targetGain
        };
        Volatile.Write(ref _pendingSnapshot, snapshot);
    }

    private static void SampleRingAzimuth(HrirEntry[] ring, double targetAz, float[] outL, float[] outR)
    {
        if (ring.Length == 1)
        {
            Array.Copy(ring[0].Left, outL, IrLength);
            Array.Copy(ring[0].Right, outR, IrLength);
            return;
        }

        // Ring is pre-sorted ascending in [-180, 180)
        int upperIdx = 0;
        for (int i = 0; i < ring.Length; i++)
        {
            if (ring[i].AzimuthDeg >= targetAz)
            {
                upperIdx = i;
                break;
            }
        }

        int lowerIdx = upperIdx - 1;
        if (lowerIdx < 0) lowerIdx = ring.Length - 1;

        var lower = ring[lowerIdx];
        var upper = ring[upperIdx];

        double span = upper.AzimuthDeg - lower.AzimuthDeg;
        if (span < 0) span += 360.0;

        double distFromLower = targetAz - lower.AzimuthDeg;
        if (distFromLower < 0) distFromLower += 360.0;

        float t = Math.Abs(span) > 1e-6 ? (float)Math.Clamp(distFromLower / span, 0.0, 1.0) : 0f;
        float invT = 1f - t;

        for (int i = 0; i < IrLength; i++)
        {
            outL[i] = lower.Left[i] * invT + upper.Left[i] * t;
            outR[i] = lower.Right[i] * invT + upper.Right[i] * t;
        }
    }

    private static void BuildFallbackIr(double sinAz, float[] outL, float[] outR)
    {
        Array.Clear(outL, 0, IrLength);
        Array.Clear(outR, 0, IrLength);

        sinAz = Math.Clamp(sinAz, -1.0, 1.0);
        double maxItdSamples = 0.00065 * SampleRate;
        double delayDiff = sinAz * maxItdSamples;

        double leftDelay = delayDiff > 0 ? delayDiff : 0;
        double rightDelay = delayDiff < 0 ? -delayDiff : 0;

        double leftGain = 1.0 - 0.35 * Math.Max(0, sinAz);
        double rightGain = 1.0 - 0.35 * Math.Max(0, -sinAz);

        WriteFractionalImpulse(outL, leftDelay, (float)leftGain);
        WriteFractionalImpulse(outR, rightDelay, (float)rightGain);
    }

    private static void WriteFractionalImpulse(float[] ir, double delaySamples, float gain)
    {
        int idx0 = (int)Math.Floor(delaySamples);
        float frac = (float)(delaySamples - idx0);
        if (idx0 >= 0 && idx0 < IrLength) ir[idx0] += gain * (1f - frac);
        if (idx0 + 1 >= 0 && idx0 + 1 < IrLength) ir[idx0 + 1] += gain * frac;
    }

    private int ReadStereo(float[] buffer, int offset, int count)
    {
        int frames = count / 2;
        if (!_isPlaying)
        {
            Array.Clear(buffer, offset, count);
            return count;
        }

        int gen = Volatile.Read(ref _sourceGeneration);
        float[] source = Volatile.Read(ref _monoSource);
        if (source.Length == 0)
        {
            Array.Clear(buffer, offset, count);
            return count;
        }

        SpatialSnapshot snap = Volatile.Read(ref _pendingSnapshot);
        float[] targetL = snap.LeftIr;
        float[] targetR = snap.RightIr;
        float targetGain = snap.TargetGain;
        float masterVol = _masterVolume;
        bool loop = _loop;
        int srcPos = Volatile.Read(ref _sourcePos);

        for (int f = 0; f < frames; f++)
        {
            if (srcPos >= source.Length)
            {
                if (loop)
                {
                    srcPos = 0;
                }
                else
                {
                    int remaining = (frames - f) * 2;
                    Array.Clear(buffer, offset + f * 2, remaining);
                    _isPlaying = false;
                    break;
                }
            }

            float sample = source[srcPos++];
            _delayLine[_delayIdx] = sample;

            _currentGain += (targetGain - _currentGain) * GainSmooth;

            float outL = 0f;
            float outR = 0f;
            int dIdx = _delayIdx;

            for (int i = 0; i < IrLength; i++)
            {
                float al = _activeLeftIr[i] + (targetL[i] - _activeLeftIr[i]) * IrSmooth;
                float ar = _activeRightIr[i] + (targetR[i] - _activeRightIr[i]) * IrSmooth;
                _activeLeftIr[i] = al;
                _activeRightIr[i] = ar;

                float x = _delayLine[dIdx];
                outL += x * al;
                outR += x * ar;

                dIdx--;
                if (dIdx < 0) dIdx = IrLength - 1;
            }

            _delayIdx++;
            if (_delayIdx >= IrLength) _delayIdx = 0;

            float g = _currentGain * masterVol;
            buffer[offset + f * 2] = Math.Clamp(outL * g, -1f, 1f);
            buffer[offset + f * 2 + 1] = Math.Clamp(outR * g, -1f, 1f);
        }

        // Only commit position if LoadWav() didn't swap in a new file mid-block
        if (Volatile.Read(ref _sourceGeneration) == gen)
        {
            Volatile.Write(ref _sourcePos, srcPos);
        }

        return count;
    }

    private static double NormalizeAzimuth(double azDeg)
    {
        double a = ((azDeg + 180.0) % 360.0 + 360.0) % 360.0 - 180.0;
        return a >= 180.0 ? -180.0 : a;
    }

    private static bool TryExtractStem(string resourceName, out string stem)
    {
        stem = string.Empty;
        if (!resourceName.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) return false;

        string withoutExt = resourceName[..^4];
        int azIdx = withoutExt.LastIndexOf("az_", StringComparison.OrdinalIgnoreCase);
        stem = azIdx >= 0 ? withoutExt[azIdx..] : withoutExt;
        return stem.Length > 0;
    }

    private static bool TryParseAngles(string name, out double az, out double el)
    {
        az = 0;
        el = 0;

        int azIdx = name.IndexOf("az_", StringComparison.OrdinalIgnoreCase);
        int elIdx = name.IndexOf("_el_", StringComparison.OrdinalIgnoreCase);
        if (azIdx < 0 || elIdx <= azIdx) return false;

        string azStr = name.Substring(azIdx + 3, elIdx - (azIdx + 3));
        string elStr = name.Substring(elIdx + 4);

        return double.TryParse(azStr, NumberStyles.Float, CultureInfo.InvariantCulture, out az)
            && double.TryParse(elStr, NumberStyles.Float, CultureInfo.InvariantCulture, out el);
    }

    public void Dispose()
    {
        _isPlaying = false;
        _output?.Dispose();
        _output = null;
    }

    private sealed class BinauralSampleProvider : ISampleProvider
    {
        private readonly BinauralEngine _engine;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2);

        public BinauralSampleProvider(BinauralEngine engine) => _engine = engine;
        public int Read(float[] buffer, int offset, int count) => _engine.ReadStereo(buffer, offset, count);
    }
}
