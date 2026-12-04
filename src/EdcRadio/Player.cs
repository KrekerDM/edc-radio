using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace EdcRadio
{
    internal sealed class Source : IDisposable
    {
        public WaveStream Reader;
        public ISampleProvider Samples;
        public TimeSpan Length;

        public void Dispose() => Reader?.Dispose();
    }

    internal static class Sources
    {
        public static Source Open(string path)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("the file is gone", path);
            WaveStream reader = null;
            try
            {
                if (Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase)) reader = Wave(path);
                reader ??= new MediaFoundationReader(path, new MediaFoundationReader.MediaFoundationReaderSettings { RequestFloatOutput = true });
                ISampleProvider samples = reader.ToSampleProvider();
                if (samples.WaveFormat.SampleRate <= 0 || samples.WaveFormat.Channels <= 0) throw new InvalidDataException("no audio in the file");
                if (samples.WaveFormat.Channels > 2) samples = new Downmix(samples);
                TimeSpan exact = Library.Duration(path);
                return new Source { Reader = reader, Samples = samples, Length = exact > TimeSpan.Zero ? exact : reader.TotalTime };
            }
            catch
            {
                reader?.Dispose();
                throw;
            }
        }

        private static WaveStream Wave(string path)
        {
            WaveFileReader reader = null;
            try
            {
                reader = new WaveFileReader(path);
                WaveFormatEncoding encoding = reader.WaveFormat.Encoding;
                if (encoding == WaveFormatEncoding.Pcm || encoding == WaveFormatEncoding.IeeeFloat) return reader;
            }
            catch (Exception e) when (Broken(e))
            {
            }
            reader?.Dispose();
            return null;
        }

        public static bool Broken(Exception e) =>
            e is IOException || e is UnauthorizedAccessException || e is ExternalException || e is InvalidOperationException
            || e is ArgumentException || e is FormatException || e is NotSupportedException || e is InvalidDataException
            || e is OverflowException || e is IndexOutOfRangeException || e is NullReferenceException || e is InvalidCastException
            || e is OutOfMemoryException || e is TypeLoadException;
    }

    internal sealed class Downmix : ISampleProvider
    {
        private const float Side = 0.7071f;
        private readonly ISampleProvider _source;
        private readonly int _channels;
        private readonly float[] _left;
        private readonly float[] _right;
        private float[] _buffer = Array.Empty<float>();

        public Downmix(ISampleProvider source)
        {
            _source = source;
            _channels = source.WaveFormat.Channels;
            (_left, _right) = Weights(_channels);
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
        }

        internal static (float[] Left, float[] Right) Weights(int channels)
        {
            string map = channels switch
            {
                3 => "LRC",
                4 => "LRlr",
                5 => "LRClr",
                6 => "LRC-lr",
                7 => "LRC-blr",
                8 => "LRC-lrlr",
                _ => null,
            };
            var left = new float[channels];
            var right = new float[channels];
            for (int c = 0; c < channels; c++)
            {
                char kind = map != null ? map[c] : (c & 1) == 0 ? 'L' : 'R';
                if (kind == 'L') left[c] = 1f;
                else if (kind == 'R') right[c] = 1f;
                else if (kind == 'C') left[c] = right[c] = Side;
                else if (kind == 'l') left[c] = Side;
                else if (kind == 'r') right[c] = Side;
                else if (kind == 'b') left[c] = right[c] = 0.5f;
            }
            float l = 0f, r = 0f;
            for (int c = 0; c < channels; c++)
            {
                l += left[c];
                r += right[c];
            }
            float most = Math.Max(1f, Math.Max(l, r));
            for (int c = 0; c < channels; c++)
            {
                left[c] /= most;
                right[c] /= most;
            }
            return (left, right);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / 2;
            int need = frames * _channels;
            if (_buffer.Length < need) _buffer = new float[need];
            int got = _source.Read(_buffer, 0, need) / _channels;
            for (int i = 0; i < got; i++)
            {
                float l = 0f, r = 0f;
                int at = i * _channels;
                for (int c = 0; c < _channels; c++)
                {
                    float v = _buffer[at + c];
                    l += v * _left[c];
                    r += v * _right[c];
                }
                buffer[offset + i * 2] = l;
                buffer[offset + i * 2 + 1] = r;
            }
            return got * 2;
        }
    }

    internal sealed class Static : ISampleProvider
    {
        private const int Rate = 22050;
        private const int Seconds = 4;
        private static readonly Lazy<float[]> Loop = new Lazy<float[]>(Make);
        private int _at;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1);

        public int Read(float[] buffer, int offset, int count)
        {
            float[] loop = Loop.Value;
            for (int i = 0; i < count; i++)
            {
                buffer[offset + i] = loop[_at];
                if (++_at == loop.Length) _at = 0;
            }
            return count;
        }

        internal static float[] Make()
        {
            int samples = Rate * Seconds;
            var loop = new float[samples];
            var rnd = new Random(7);
            double low = 0, band = 0;
            for (int i = 0; i < samples; i++)
            {
                double white = rnd.NextDouble() * 2 - 1;
                low += 0.08 * (white - low);
                band = 0.6 * band + 0.4 * (white - low);
                double crackle = rnd.NextDouble() < 0.002 ? (rnd.NextDouble() * 2 - 1) * 0.9 : 0;
                double edge = Math.Min(1.0, Math.Min(i, samples - 1 - i) / 400.0);
                double v = Math.Max(-1, Math.Min(1, (band * 0.7 + low * 0.5) * edge + crackle));
                loop[i] = (short)(v * 12000) / 32768f;
            }
            return loop;
        }
    }

    internal sealed class Feed : ISampleProvider, IDisposable
    {
        private readonly Source _source;
        private readonly object _lock = new object();
        private readonly int _channels;
        private float _gain;
        private long _frames;
        private volatile bool _drained;
        private volatile bool _restart;
        private bool _closed;
        private volatile Exception _error;
        private volatile float _volume;

        internal static readonly TimeSpan Exact = TimeSpan.FromMinutes(60);

        public Feed(Source source)
        {
            _source = source;
            WaveFormat = source.Samples.WaveFormat;
            _channels = WaveFormat.Channels;
        }

        public WaveFormat WaveFormat { get; }

        public int Rate => WaveFormat.SampleRate;

        public float Volume
        {
            get => _volume;
            set => _volume = value;
        }

        public long Frames => Interlocked.Read(ref _frames);

        public bool Drained => _drained;

        public Exception Error => _error;

        public void Mute() => _restart = true;

        public int Read(float[] buffer, int offset, int count)
        {
            lock (_lock)
            {
                if (_closed || _drained) return 0;
                int n;
                try
                {
                    n = _source.Samples.Read(buffer, offset, count - count % _channels);
                }
                catch (Exception e) when (Sources.Broken(e))
                {
                    _error = e;
                    n = 0;
                }
                n -= n % _channels;
                if (n <= 0)
                {
                    _drained = true;
                    return 0;
                }
                int frames = n / _channels;
                if (_restart)
                {
                    _restart = false;
                    _gain = 0f;
                }
                float start = _gain, target = _volume;
                for (int f = 0; f < frames; f++)
                {
                    float g = start + (target - start) * (f + 1) / frames;
                    int at = offset + f * _channels;
                    for (int c = 0; c < _channels; c++) buffer[at + c] *= g;
                }
                _gain = target;
                Interlocked.Add(ref _frames, frames);
                return n;
            }
        }

        public void Skip(TimeSpan time)
        {
            lock (_lock)
            {
                long frames = (long)(time.TotalSeconds * Rate);
                if (_closed || frames <= 0) return;
                WaveStream reader = _source.Reader;
                try
                {
                    if (reader is WaveFileReader || (reader != null && time > Exact))
                    {
                        if (!(reader is WaveFileReader)) _source.Samples.Read(new float[4096 * _channels], 0, 4096 * _channels);
                        reader.CurrentTime = time;
                        Interlocked.Exchange(ref _frames, frames);
                        return;
                    }
                    var scratch = new float[16384 * _channels];
                    long left = frames;
                    while (left > 0)
                    {
                        int n = _source.Samples.Read(scratch, 0, (int)Math.Min(scratch.Length, left * _channels));
                        n -= n % _channels;
                        if (n <= 0) break;
                        left -= n / _channels;
                    }
                    Interlocked.Exchange(ref _frames, frames - left);
                }
                catch (Exception e) when (Sources.Broken(e))
                {
                    _error = e;
                    _drained = true;
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_closed) return;
                _closed = true;
                try
                {
                    _source.Dispose();
                }
                catch (Exception e) when (Sources.Broken(e))
                {
                }
            }
        }
    }

    internal static class Devices
    {
        private static readonly object Gate = new object();
        private static MMDeviceEnumerator _enumerator;
        private static Watcher _watcher;
        private static bool _started;

        public static event Action Changed;

        public static void Watch()
        {
            lock (Gate)
            {
                if (_started) return;
                _started = true;
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var enumerator = new MMDeviceEnumerator();
                    var watcher = new Watcher();
                    enumerator.RegisterEndpointNotificationCallback(watcher);
                    lock (Gate)
                    {
                        _enumerator = enumerator;
                        _watcher = watcher;
                    }
                }
                catch (Exception e) when (Sources.Broken(e))
                {
                    Log.Write("audio devices are not watched: " + Log.Describe(e));
                }
            });
        }

        internal static void Raise() => ThreadPool.QueueUserWorkItem(_ => Changed?.Invoke());

        private sealed class Watcher : IMMNotificationClient
        {
            public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
            {
                if (flow == DataFlow.Render && role == Role.Console) Raise();
            }

            public void OnDeviceAdded(string pwstrDeviceId)
            {
            }

            public void OnDeviceRemoved(string deviceId)
            {
            }

            public void OnDeviceStateChanged(string deviceId, DeviceState newState)
            {
            }

            public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
            {
            }
        }
    }

    internal sealed class Player : IDisposable
    {
        private const int Latency = 100;
        private const int Retry = 2000;
        private static readonly SynchronizationContext Pool = new SynchronizationContext();

        internal static volatile bool Outputs = true;
        private static int _unheard;

        private readonly SynchronizationContext _ui;
        private readonly object _gate = new object();
        private readonly Action _moved;
        private Feed _feed;
        private WasapiOut _out;
        private Timer _silent;
        private Timer _retry;
        private Stopwatch _silentClock;
        private long _silentBase;
        private long _mark;
        private int _draining;
        private int _generation;
        private bool _want;
        private bool _done;
        private bool _watching;
        private bool _disposed;
        private volatile float _volume;

        public event Action Opened;
        public event Action Ended;
        public event Action Failed;

        public Player()
        {
            _ui = SynchronizationContext.Current ?? Pool;
            _moved = () => Reconnect(Volatile.Read(ref _generation), true);
            Devices.Watch();
        }

        public Exception Error { get; private set; }

        public TimeSpan Length { get; private set; }

        public bool Silent { get; private set; }

        public float Volume
        {
            get => _volume;
            set
            {
                _volume = Math.Max(0f, Math.Min(1f, value));
                Feed feed = _feed;
                if (feed != null) feed.Volume = _volume;
            }
        }

        public TimeSpan Position
        {
            get
            {
                Feed feed = _feed;
                if (feed == null) return TimeSpan.Zero;
                long frames = feed.Frames;
                long buffered = _out == null ? 0 : Math.Min((long)feed.Rate * Latency / 1000, Math.Max(0, frames - Volatile.Read(ref _mark)));
                return TimeSpan.FromSeconds(Math.Max(0, frames - buffered) / (double)feed.Rate);
            }
        }

        public void Open(string path, TimeSpan start = default) => Begin(() => Sources.Open(path), start);

        public void Open(Func<Source> make) => Begin(make, TimeSpan.Zero);

        public void Play()
        {
            lock (_gate)
            {
                if (_disposed || _done) return;
                _want = true;
                Resume();
            }
        }

        public void Pause()
        {
            lock (_gate)
            {
                _want = false;
                _out?.Pause();
                StopSilent();
            }
        }

        public void Stop()
        {
            lock (_gate)
            {
                _want = false;
                _out?.Pause();
                StopSilent();
            }
        }

        public void Close()
        {
            lock (_gate)
            {
                _generation++;
                _want = false;
                Release();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _generation++;
                _want = false;
                Release();
            }
        }

        private void Begin(Func<Source> make, TimeSpan start)
        {
            int generation;
            lock (_gate)
            {
                if (_disposed) return;
                Release();
                generation = ++_generation;
                _done = false;
                Error = null;
                Length = TimeSpan.Zero;
            }
            ThreadPool.QueueUserWorkItem(_ => Load(make, start, generation));
        }

        private void Load(Func<Source> make, TimeSpan start, int generation)
        {
            if (!Live(generation)) return;
            Source source;
            try
            {
                source = make();
            }
            catch (Exception e) when (Sources.Broken(e))
            {
                lock (_gate)
                {
                    if (generation != _generation || _disposed) return;
                    Finish(generation, e);
                }
                return;
            }
            var feed = new Feed(source) { Volume = _volume };
            if (start > TimeSpan.Zero && source.Length > TimeSpan.Zero)
            {
                TimeSpan end = source.Length - TimeSpan.FromSeconds(1);
                feed.Skip(start < end ? start : end > TimeSpan.Zero ? end : TimeSpan.Zero);
            }
            if (feed.Error != null)
            {
                Exception error = feed.Error;
                feed.Dispose();
                lock (_gate)
                {
                    if (generation == _generation && !_disposed) Finish(generation, error);
                }
                return;
            }
            WasapiOut output = Live(generation) ? Connect(feed, out Exception problem) : null;
            lock (_gate)
            {
                if (generation != _generation || _disposed)
                {
                    Discard(output, feed);
                    return;
                }
                _feed = feed;
                feed.Volume = _volume;
                Length = source.Length;
                Volatile.Write(ref _mark, feed.Frames);
                Attach(output, generation);
                if (!_watching)
                {
                    Devices.Changed += _moved;
                    _watching = true;
                }
                if (_want) Resume();
                if (output == null) ScheduleRetry(generation);
                Post(generation, () => Opened?.Invoke());
            }
        }

        private bool Live(int generation)
        {
            lock (_gate) return generation == _generation && !_disposed;
        }

        private static WasapiOut Connect(Feed feed, out Exception problem)
        {
            problem = null;
            if (!Outputs) return null;
            WasapiOut output = null;
            try
            {
                output = new WasapiOut(AudioClientShareMode.Shared, true, Latency);
                output.Init(feed);
                if (Interlocked.Exchange(ref _unheard, 0) == 1) Log.Write("sound output is back");
                return output;
            }
            catch (Exception e) when (Sources.Broken(e))
            {
                problem = e;
                if (Interlocked.Exchange(ref _unheard, 1) == 0) Log.Write("no sound output: " + Log.Describe(e));
                Discard(output, null);
                return null;
            }
        }

        private void Attach(WasapiOut output, int generation)
        {
            _out = output;
            Silent = output == null;
            if (output != null) output.PlaybackStopped += (s, e) => ThreadPool.QueueUserWorkItem(_ => Stopped(output, generation, e.Exception));
        }

        private void Resume()
        {
            if (_feed == null) return;
            if (_out != null)
            {
                if (_out.PlaybackState != PlaybackState.Playing)
                {
                    Volatile.Write(ref _mark, _feed.Frames);
                    _feed.Mute();
                }
                _out.Play();
            }
            else StartSilent();
        }

        private void Stopped(WasapiOut output, int generation, Exception error)
        {
            lock (_gate)
            {
                if (output != _out || generation != _generation || _disposed || _feed == null) return;
                Feed feed = _feed;
                if (feed.Error != null)
                {
                    Finish(generation, feed.Error);
                    return;
                }
                if (error == null && feed.Drained)
                {
                    Finish(generation, null);
                    return;
                }
                Log.Write("sound output stopped: " + Log.Describe(error));
                _out = null;
                Silent = true;
                if (_want) StartSilent();
                ScheduleRetry(generation);
            }
            Discard(output, null);
        }

        private void Finish(int generation, Exception error)
        {
            if (_done) return;
            _done = true;
            _want = false;
            StopSilent();
            Error = error;
            Post(generation, error == null ? () => Ended?.Invoke() : () => Failed?.Invoke());
        }

        private void Post(int generation, Action raise)
        {
            _ui.Post(_ =>
            {
                if (Live(generation)) raise();
            }, null);
        }

        private void ScheduleRetry(int generation)
        {
            _retry?.Dispose();
            _retry = new Timer(_ => Reconnect(generation, false), null, Retry, Timeout.Infinite);
        }

        private void Reconnect(int generation, bool move)
        {
            Feed feed;
            lock (_gate)
            {
                if (generation != _generation || _disposed || _done || _feed == null || (!move && _out != null)) return;
                feed = _feed;
            }
            WasapiOut output = Connect(feed, out Exception problem);
            WasapiOut old;
            lock (_gate)
            {
                if (generation != _generation || _disposed || _done || _feed != feed || (!move && _out != null))
                {
                    Discard(output, null);
                    return;
                }
                if (output == null)
                {
                    if (_out == null) ScheduleRetry(generation);
                    return;
                }
                old = _out;
                old?.Pause();
                Volatile.Write(ref _mark, feed.Frames);
                Attach(output, generation);
                StopSilent();
                feed.Mute();
                if (_want) output.Play();
            }
            if (old != null) Discard(old, null);
        }

        private void StartSilent()
        {
            if (_silent != null || _feed == null) return;
            _silentClock = Stopwatch.StartNew();
            _silentBase = _feed.Frames;
            int generation = _generation;
            _silent = new Timer(_ => Drain(generation), null, 50, 50);
        }

        private void StopSilent()
        {
            _silent?.Dispose();
            _silent = null;
        }

        private void Drain(int generation)
        {
            if (Interlocked.Exchange(ref _draining, 1) == 1) return;
            try
            {
                Feed feed;
                long due;
                lock (_gate)
                {
                    if (generation != _generation || _silent == null || _feed == null) return;
                    feed = _feed;
                    due = _silentBase + (long)(_silentClock.Elapsed.TotalSeconds * feed.Rate) - feed.Frames;
                }
                if (due <= 0) return;
                int frames = (int)Math.Min(due, feed.Rate);
                var scratch = new float[frames * feed.WaveFormat.Channels];
                feed.Read(scratch, 0, scratch.Length);
                if (!feed.Drained) return;
                lock (_gate)
                {
                    if (generation == _generation && _feed == feed && !_disposed) Finish(generation, feed.Error);
                }
            }
            finally
            {
                Volatile.Write(ref _draining, 0);
            }
        }

        private void Release()
        {
            StopSilent();
            _retry?.Dispose();
            _retry = null;
            if (_watching)
            {
                Devices.Changed -= _moved;
                _watching = false;
            }
            WasapiOut output = _out;
            Feed feed = _feed;
            _out = null;
            _feed = null;
            Silent = false;
            if (output != null || feed != null) ThreadPool.QueueUserWorkItem(_ => Discard(output, feed));
        }

        private static void Discard(WasapiOut output, Feed feed)
        {
            if (output != null)
            {
                try
                {
                    output.Dispose();
                }
                catch (Exception e) when (Sources.Broken(e))
                {
                }
            }
            feed?.Dispose();
        }
    }
}
