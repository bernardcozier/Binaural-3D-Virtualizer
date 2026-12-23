using System.Reflection;
using NAudio.Wave;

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

    private WaveOutEvent? _output;
    private float[] _monoSource = Array.Empty<float>();
    private int _sourcePos;
    private bool _loop = true;
    private bool _isPlaying;

    private readonly object _lock = new();
    private double _x = 0.0;
    private double _y = 0.0;
    private double _z = -0.60;

    private readonly List<HrirEntry> _hrirDatabase = new();
    private readonly int _irLength = 128;
    private float[] _activeLeftIr;
    private float[] _activeRightIr;
    private float[] _targetLeftIr;
    private float[] _targetRightIr;
    private float[] _delayLine;
    private int _delayIdx;
    private float _currentGain = 0.5f;
    private float _targetGain = 0.5f;
    private float _masterVolume = 0.25f;
    private bool _usingMeasuredDataset;

    public bool UsingMeasuredDataset => _usingMeasuredDataset;
    public string DatasetStatus { get; private set; } = "Fallback analytical IR (no embedded HRIR .wav files found)";

    public BinauralEngine()
    {
        _activeLeftIr = new float[_irLength];
        _activeRightIr = new float[_irLength];
        _targetLeftIr = new float[_irLength];
        _targetRightIr = new float[_irLength];
        _delayLine = new float[_irLength];

        TryLoadEmbeddedHrir();
        UpdateSpatialTarget();
        Array.Copy(_targetLeftIr, _activeLeftIr, _irLength);
        Array.Copy(_targetRightIr, _activeRightIr, _irLength);
        _currentGain = _targetGain;
    }

        public void TryLoadEmbeddedHrir()
    {
        _hrirDatabase.Clear();
        _usingMeasuredDataset = false;

        var asm = Assembly.GetExecutingAssembly();
        var names = asm.GetManifestResourceNames()
            .Where(n => n.Contains(".hrir.", StringComparison.OrdinalIgnoreCase)
                     && n.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));

        foreach (var resName in names)
        {
            var filePart = resName.Split(".hrir.", StringSplitOptions.RemoveEmptyEntries).Last();
            var stem = Path.GetFileNameWithoutExtension(filePart);
            if (!TryParseAngles(stem, out double az, out double el))
                continue;

            try
            {
                using var stream = asm.GetManifestResourceStream(resName);
                if (stream == null) continue;

                using var reader = new WaveFileReader(stream);
                var sp = reader.ToSampleProvider();
                int channels = sp.WaveFormat.Channels;
                if (channels < 2) continue;

                var buffer = new float[channels * _irLength];
                int read = sp.Read(buffer, 0, buffer.Length);
                int frames = read / channels;
                if (frames <= 0) continue;

                var left = new float[_irLength];
                var right = new float[_irLength];
                for (int i = 0; i < Math.Min(frames, _irLength); i++)
                {
                    left[i] = buffer[i * channels];
                    right[i] = buffer[i * channels + 1];
                }

                _hrirDatabase.Add(new HrirEntry
                {
                    AzimuthDeg = az,
                    ElevationDeg = el,
                    Left = left,
                    Right = right
                });
            }
            catch { }
        }

        if (_hrirDatabase.Count > 0)
        {
            float globalMax = 0f;
            foreach (var entry in _hrirDatabase)
            {
                for (int i = 0; i < _irLength; i++)
                {
                    float al = Math.Abs(entry.Left[i]);
                    float ar = Math.Abs(entry.Right[i]);
                    if (al > globalMax) globalMax = al;
                    if (ar > globalMax) globalMax = ar;
                }
            }
            if (globalMax > 1e-5f)
            {
                float globalScale = 0.5f / globalMax;
                foreach (var entry in _hrirDatabase)
                {
                    for (int i = 0; i < _irLength; i++)
                    {
                        entry.Left[i] *= globalScale;
                        entry.Right[i] *= globalScale;
                    }
                }
            }
        }

        if (_hrirDatabase.Count > 0)
        {
            _usingMeasuredDataset = true;
            DatasetStatus = $"Loaded {_hrirDatabase.Count} embedded HRIR pairs";
        }
    }


    private static bool TryParseAngles(string name, out double az, out double el)
    {
        az = 0;
        el = 0;

        // Format: az_+030_el_-10
        var azIdx = name.IndexOf("az_", StringComparison.OrdinalIgnoreCase);
        var elIdx = name.IndexOf("_el_", StringComparison.OrdinalIgnoreCase);
        if (azIdx >= 0 && elIdx > azIdx)
        {
            var azStr = name.Substring(azIdx + 3, elIdx - (azIdx + 3));
            var elStr = name.Substring(elIdx + 4);
            if (double.TryParse(azStr, out az) && double.TryParse(elStr, out el))
                return true;
        }

        return false;
    }

    public void LoadWav(string filePath)
    {
        Stop();
        using var reader = new AudioFileReader(filePath);
        int channels = reader.WaveFormat.Channels;
        var allSamples = new List<float>();
        var chunk = new float[reader.WaveFormat.SampleRate * channels];
        int read;
        while ((read = reader.Read(chunk, 0, chunk.Length)) > 0)
        {
            int frames = read / channels;
            for (int i = 0; i < frames; i++)
            {
                float sum = 0;
                for (int c = 0; c < channels; c++)
                    sum += chunk[i * channels + c];
                allSamples.Add(sum / channels);
            }
        }

        lock (_lock)
        {
            _monoSource = allSamples.ToArray();
            _sourcePos = 0;
        }
    }

    public void SetPosition(double x, double y, double z)
    {
        lock (_lock)
        {
            _x = x;
            _y = y;
            _z = z;
            UpdateSpatialTarget();
        }
    }

    public void SetMasterVolume(float volume)
    {
        lock (_lock) _masterVolume = Math.Clamp(volume, 0f, 1f);
    }

    public void SetLoop(bool loop)
    {
        lock (_lock) _loop = loop;
    }

    public void Play()
    {
        if (_monoSource.Length == 0)
            return;

        if (_output == null)
        {
            var provider = new BinauralSampleProvider(this);
            _output = new WaveOutEvent { DesiredLatency = 60 };
            _output.Init(provider);
        }

        _isPlaying = true;
        _output.Play();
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

        // Exact user volume formula: 100% at d=0.10, 50% at d=1.00
        _targetGain = (float)(1.0 / (1.0 + (d - HeadRadius) / (1.0 - HeadRadius)));

        // Azimuth: 0° = front (+Z), +90° = right (+X), -90° = left (-X), ±180° = back (-Z)
        double azDeg = Math.Atan2(_x, _z) * (180.0 / Math.PI);
        double horiz = Math.Sqrt(_x * _x + _z * _z);
        double elDeg = Math.Atan2(_y, horiz) * (180.0 / Math.PI);

        if (_usingMeasuredDataset && _hrirDatabase.Count > 0)
        {
            // Inverse-distance weighted interpolation across 4 nearest measured HRIR pairs
            var nearest = _hrirDatabase
                .Select(e => new { Entry = e, Dist = AngularDistanceDeg(azDeg, elDeg, e.AzimuthDeg, e.ElevationDeg) })
                .OrderBy(a => a.Dist)
                .Take(4)
                .ToList();

            Array.Clear(_targetLeftIr, 0, _irLength);
            Array.Clear(_targetRightIr, 0, _irLength);

            double weightSum = 0;
            foreach (var item in nearest)
            {
                double w = 1.0 / Math.Max(0.5, item.Dist * item.Dist);
                weightSum += w;
                for (int i = 0; i < _irLength; i++)
                {
                    _targetLeftIr[i] += (float)(item.Entry.Left[i] * w);
                    _targetRightIr[i] += (float)(item.Entry.Right[i] * w);
                }
            }

            float invW = (float)(1.0 / Math.Max(1e-6, weightSum));
            for (int i = 0; i < _irLength; i++)
            {
                _targetLeftIr[i] *= invW;
                _targetRightIr[i] *= invW;
            }
        }
        else
        {
            // Fallback fractional-delay ITD + ILD impulse so playback works immediately before adding HRIR files
            double sinAz = Math.Clamp(_x / d, -1.0, 1.0);
            double maxItdSamples = 0.00065 * SampleRate; // ~0.65 ms max ITD
            double delayDiff = sinAz * maxItdSamples;

            double leftDelay = delayDiff > 0 ? delayDiff : 0;
            double rightDelay = delayDiff < 0 ? -delayDiff : 0;

            double leftGain = 1.0 - 0.35 * Math.Max(0, sinAz);
            double rightGain = 1.0 - 0.35 * Math.Max(0, -sinAz);

            // Subtle elevation brightness cue
            double elevFactor = Math.Clamp(_y / d, -1.0, 1.0);
            double hfScale = 0.85 + 0.15 * elevFactor;

            BuildSimpleIr(_targetLeftIr, leftDelay, leftGain * hfScale);
            BuildSimpleIr(_targetRightIr, rightDelay, rightGain * hfScale);
        }
    }

    private void BuildSimpleIr(float[] ir, double delaySamples, double gain)
    {
        Array.Clear(ir, 0, ir.Length);
        int idx = Math.Clamp((int)Math.Floor(delaySamples), 0, ir.Length - 2);
        double frac = delaySamples - idx;
        ir[idx] = (float)(gain * (1.0 - frac));
        ir[idx + 1] = (float)(gain * frac);
    }

    private static double AngularDistanceDeg(double az1, double el1, double az2, double el2)
    {
        double dAz = az1 - az2;
        while (dAz > 180) dAz -= 360;
        while (dAz < -180) dAz += 360;
        double dEl = el1 - el2;
        return Math.Sqrt(dAz * dAz + dEl * dEl);
    }

    private int ReadStereo(float[] buffer, int offset, int count)
    {
        int frames = count / 2;
        lock (_lock)
        {
            if (!_isPlaying || _monoSource.Length == 0)
            {
                Array.Clear(buffer, offset, count);
                return count;
            }

            const float smooth = 0.004f;
            for (int f = 0; f < frames; f++)
            {
                if (_sourcePos >= _monoSource.Length)
                {
                    if (_loop)
                        _sourcePos = 0;
                    else
                    {
                        _isPlaying = false;
                        Array.Clear(buffer, offset + f * 2, (frames - f) * 2);
                        break;
                    }
                }

                _delayLine[_delayIdx] = _monoSource[_sourcePos++];
                _currentGain += (_targetGain - _currentGain) * smooth;

                float outL = 0;
                float outR = 0;
                for (int i = 0; i < _irLength; i++)
                {
                    _activeLeftIr[i] += (_targetLeftIr[i] - _activeLeftIr[i]) * smooth;
                    _activeRightIr[i] += (_targetRightIr[i] - _activeRightIr[i]) * smooth;

                    int dIdx = _delayIdx - i;
                    if (dIdx < 0) dIdx += _irLength;
                    float s = _delayLine[dIdx];
                    outL += s * _activeLeftIr[i];
                    outR += s * _activeRightIr[i];
                }

                _delayIdx++;
                if (_delayIdx >= _irLength) _delayIdx = 0;

                buffer[offset + f * 2] = Math.Clamp(outL * _currentGain * _masterVolume * 2.5f, -1f, 1f);
                buffer[offset + f * 2 + 1] = Math.Clamp(outR * _currentGain * _masterVolume * 2.5f, -1f, 1f);
            }
        }
        return count;
    }

    public void Dispose()
    {
        _output?.Stop();
        _output?.Dispose();
    }

    private sealed class BinauralSampleProvider : ISampleProvider
    {
        private readonly BinauralEngine _engine;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2);

        public BinauralSampleProvider(BinauralEngine engine) => _engine = engine;
        public int Read(float[] buffer, int offset, int count) => _engine.ReadStereo(buffer, offset, count);
    }
}





