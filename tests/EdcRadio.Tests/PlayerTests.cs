using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.Wave;
using Xunit;

namespace EdcRadio.Tests
{
    public sealed class PlayerTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "edc-radio-player-" + Guid.NewGuid().ToString("N"));

        public PlayerTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            Player.Outputs = true;
            try
            {
                Directory.Delete(_dir, true);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
            }
        }

        private sealed class Fixed : ISampleProvider
        {
            private readonly float[] _data;
            private int _at;

            public Fixed(int channels, float[] data)
            {
                _data = data;
                WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(44100, channels);
            }

            public WaveFormat WaveFormat { get; }

            public int Read(float[] buffer, int offset, int count)
            {
                int n = Math.Min(count, _data.Length - _at);
                Array.Copy(_data, _at, buffer, offset, n);
                _at += n;
                return n;
            }
        }

        private sealed class Stuck : ISampleProvider
        {
            private readonly ManualResetEventSlim _gate;

            public Stuck(ManualResetEventSlim gate) => _gate = gate;

            public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(44100, 1);

            public int Read(float[] buffer, int offset, int count)
            {
                _gate.Wait(5000);
                return count;
            }
        }

        private sealed class Throwing : ISampleProvider
        {
            public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);

            public int Read(float[] buffer, int offset, int count) => throw new InvalidDataException("bad frame");
        }

        private sealed class Events
        {
            public readonly ManualResetEventSlim Opened = new ManualResetEventSlim();
            public readonly ManualResetEventSlim Ended = new ManualResetEventSlim();
            public readonly ManualResetEventSlim Failed = new ManualResetEventSlim();
            public int OpenedCount;
            public int FailedCount;

            public Events(Player player)
            {
                player.Opened += () =>
                {
                    Interlocked.Increment(ref OpenedCount);
                    Opened.Set();
                };
                player.Ended += () => Ended.Set();
                player.Failed += () =>
                {
                    Interlocked.Increment(ref FailedCount);
                    Failed.Set();
                };
            }
        }

        private string Tone(string name, double seconds, int rate = 44100, int bits = 16, int channels = 2, bool real = false)
        {
            string path = Path.Combine(_dir, name);
            var format = real ? WaveFormat.CreateIeeeFloatWaveFormat(rate, channels) : new WaveFormat(rate, bits, channels);
            using (var w = new WaveFileWriter(path, format))
            {
                int frames = (int)(seconds * rate);
                var frame = new float[channels];
                for (int i = 0; i < frames; i++)
                {
                    float v = 0.2f * (float)Math.Sin(2 * Math.PI * 440 * i / rate);
                    for (int c = 0; c < channels; c++) frame[c] = v;
                    w.WriteSamples(frame, 0, channels);
                }
            }
            return path;
        }

        private static string Asset(string name) => Path.Combine(AppContext.BaseDirectory, "Assets", name);

        private static bool NoMediaFoundation(Player player) =>
            player.Error is ExternalException || player.Error is TypeLoadException || player.Error is InvalidOperationException;

        [Fact]
        public void StaticIsTheOldFourSecondLoop()
        {
            float[] loop = Static.Make();
            Assert.Equal(22050 * 4, loop.Length);
            Assert.All(loop, v => Assert.InRange(v, -1f, 1f));
            double rms = Math.Sqrt(loop.Average(v => v * (double)v));
            Assert.InRange(rms, 0.01, 0.5);
            var noise = new Static();
            var buffer = new float[loop.Length + 3];
            Assert.Equal(buffer.Length, noise.Read(buffer, 0, buffer.Length));
            Assert.Equal(loop[0], buffer[loop.Length]);
            Assert.Equal(loop[2], buffer[loop.Length + 2]);
        }

        [Fact]
        public void DownmixPutsEachSpeakerOnItsSide()
        {
            var six = new Downmix(new Fixed(6, new float[] { 1, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1 }));
            Assert.Equal(2, six.WaveFormat.Channels);
            var b = new float[12];
            Assert.Equal(12, six.Read(b, 0, 12));
            float front = 1f / (1f + 2 * 0.7071f), side = 0.7071f * front;
            Assert.Equal(front, b[0], 4);
            Assert.Equal(0f, b[1], 4);
            Assert.Equal(0f, b[2], 4);
            Assert.Equal(front, b[3], 4);
            Assert.Equal(side, b[4], 4);
            Assert.Equal(side, b[5], 4);
            Assert.Equal(0f, b[6], 4);
            Assert.Equal(0f, b[7], 4);
            Assert.Equal(side, b[8], 4);
            Assert.Equal(0f, b[9], 4);
            Assert.Equal(0f, b[10], 4);
            Assert.Equal(side, b[11], 4);
            foreach (int n in new[] { 3, 4, 5, 6, 7, 8, 12 })
            {
                var (left, right) = Downmix.Weights(n);
                Assert.InRange(left.Sum(), 0.99f, 1.01f);
                Assert.InRange(right.Sum(), 0.99f, 1.01f);
            }
        }

        [Fact]
        public async System.Threading.Tasks.Task FeedAnswersPositionWhileADecodeIsStuck()
        {
            var gate = new ManualResetEventSlim();
            var feed = new Feed(new Source { Samples = new Stuck(gate) });
            var reading = System.Threading.Tasks.Task.Run(() => feed.Read(new float[64], 0, 64));
            Thread.Sleep(200);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            long frames = feed.Frames;
            bool drained = feed.Drained;
            Exception error = feed.Error;
            feed.Mute();
            Assert.True(watch.ElapsedMilliseconds < 100, "the getters waited " + watch.ElapsedMilliseconds + " ms");
            Assert.Equal(0, frames);
            Assert.False(drained);
            Assert.Null(error);
            gate.Set();
            await reading.WaitAsync(TimeSpan.FromSeconds(2));
        }

        [Fact]
        public void MuteMakesTheNextReadFadeInFromSilence()
        {
            var feed = new Feed(new Source { Samples = new Fixed(1, Enumerable.Repeat(1f, 400).ToArray()) }) { Volume = 0.8f };
            var b = new float[100];
            feed.Read(b, 0, 100);
            feed.Read(b, 0, 100);
            Assert.Equal(0.8f, b[0], 4);
            feed.Mute();
            feed.Read(b, 0, 100);
            Assert.Equal(0.008f, b[0], 4);
            Assert.Equal(0.8f, b[99], 4);
        }

        [Fact]
        public void FeedRampsTheVolumeCountsFramesAndDrains()
        {
            var feed = new Feed(new Source { Samples = new Fixed(1, Enumerable.Repeat(1f, 250).ToArray()) }) { Volume = 0.5f };
            var b = new float[100];
            Assert.Equal(100, feed.Read(b, 0, 100));
            Assert.Equal(0.005f, b[0], 4);
            Assert.Equal(0.5f, b[99], 4);
            for (int i = 1; i < 100; i++) Assert.True(b[i] >= b[i - 1]);
            Assert.Equal(100, feed.Read(b, 0, 100));
            Assert.All(b, v => Assert.Equal(0.5f, v, 4));
            Assert.Equal(200, feed.Frames);
            Assert.Equal(50, feed.Read(b, 0, 100));
            Assert.Equal(0, feed.Read(b, 0, 100));
            Assert.True(feed.Drained);
            Assert.Null(feed.Error);
        }

        [Fact]
        public void FeedTurnsAReadErrorIntoAnEndWithTheError()
        {
            var feed = new Feed(new Source { Samples = new Throwing() });
            Assert.Equal(0, feed.Read(new float[64], 0, 64));
            Assert.True(feed.Drained);
            Assert.IsType<InvalidDataException>(feed.Error);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void PlaysAWaveToTheEnd(bool outputs)
        {
            Player.Outputs = outputs;
            string file = Tone("end.wav", 0.8);
            using (var player = new Player { Volume = 0f })
            {
                var events = new Events(player);
                player.Open(file);
                player.Play();
                Assert.True(events.Opened.Wait(5000), "never opened");
                Assert.Equal(0.8, player.Length.TotalSeconds, 1);
                if (!outputs) Assert.True(player.Silent);
                Assert.True(events.Ended.Wait(6000), "never ended");
                Assert.False(events.Failed.IsSet);
            }
        }

        [Theory]
        [InlineData(24, false)]
        [InlineData(32, true)]
        public void PlaysOtherWaveFormats(int bits, bool real)
        {
            string file = Tone("format.wav", 0.4, 48000, bits, 1, real);
            using (var player = new Player { Volume = 0f })
            {
                var events = new Events(player);
                player.Open(file);
                player.Play();
                Assert.True(events.Opened.Wait(5000), "never opened: " + Log.Describe(player.Error));
                Assert.True(events.Ended.Wait(6000), "never ended");
            }
        }

        [Fact]
        public void StartsAtTheRequestedOffsetBeforePlaying()
        {
            string file = Tone("offset.wav", 3.0);
            using (var player = new Player { Volume = 0f })
            {
                var events = new Events(player);
                player.Open(file, TimeSpan.FromSeconds(2));
                Assert.True(events.Opened.Wait(5000));
                Assert.Equal(2.0, player.Position.TotalSeconds, 1);
                player.Open(file, TimeSpan.FromMinutes(5));
                events.Opened.Reset();
                Assert.True(events.Opened.Wait(5000));
                Assert.InRange(player.Position.TotalSeconds, 1.5, 2.1);
            }
        }

        [Fact]
        public void PositionMovesWhilePlayingAndHoldsWhilePaused()
        {
            Player.Outputs = false;
            string file = Tone("pause.wav", 3.0);
            using (var player = new Player { Volume = 0f })
            {
                var events = new Events(player);
                player.Open(file);
                player.Play();
                Assert.True(events.Opened.Wait(5000));
                Thread.Sleep(700);
                player.Pause();
                double held = player.Position.TotalSeconds;
                Assert.InRange(held, 0.3, 1.2);
                Thread.Sleep(500);
                Assert.Equal(held, player.Position.TotalSeconds, 2);
                player.Stop();
                Assert.Equal(held, player.Position.TotalSeconds, 2);
            }
        }

        [Theory]
        [InlineData("tone.flac")]
        [InlineData("tone.mp3")]
        public void SkippingLandsOnTheExactSample(string name)
        {
            string file = Path.Combine(_dir, name);
            File.Copy(Asset(name), file);
            Source whole, skipped;
            try
            {
                whole = Sources.Open(file);
                skipped = Sources.Open(file);
            }
            catch (Exception e) when (e is ExternalException || e is TypeLoadException || e is InvalidOperationException)
            {
                return;
            }
            using (whole)
            using (skipped)
            {
                int channels = whole.Samples.WaveFormat.Channels, rate = whole.Samples.WaveFormat.SampleRate;
                var all = new List<float>();
                var buffer = new float[4096 * channels];
                int n;
                while ((n = whole.Samples.Read(buffer, 0, buffer.Length)) > 0) all.AddRange(buffer.Take(n));
                var feed = new Feed(skipped) { Volume = 1f };
                feed.Skip(TimeSpan.FromSeconds(0.5));
                Assert.Equal(rate / 2, feed.Frames);
                var part = new float[2048 * channels];
                Assert.Equal(part.Length, skipped.Samples.Read(part, 0, part.Length));
                int at = rate / 2 * channels;
                for (int i = 0; i < part.Length; i++) Assert.Equal(all[at + i], part[i], 5);
            }
        }

        [Fact]
        public void AMissingFileFails()
        {
            using (var player = new Player())
            {
                var events = new Events(player);
                player.Open(Path.Combine(_dir, "gone.flac"));
                player.Play();
                Assert.True(events.Failed.Wait(5000));
                Assert.IsType<FileNotFoundException>(player.Error);
                Assert.False(events.Opened.IsSet);
            }
        }

        [Fact]
        public void BrokenFilesFailInsteadOfThrowing()
        {
            var rnd = new Random(5);
            foreach (string name in new[] { "junk.flac", "junk.mp3", "junk.wav", "junk.m4a", "empty.flac" })
            {
                string path = Path.Combine(_dir, name);
                var bytes = new byte[name.StartsWith("empty", StringComparison.Ordinal) ? 0 : 4096];
                rnd.NextBytes(bytes);
                File.WriteAllBytes(path, bytes);
                using (var player = new Player { Volume = 0f })
                {
                    var events = new Events(player);
                    player.Open(path);
                    player.Play();
                    Assert.True(events.Failed.Wait(8000) || events.Ended.Wait(8000), name + " neither failed nor ended");
                    Assert.False(events.Opened.IsSet && !events.Ended.IsSet && !events.Failed.IsSet);
                }
            }
        }

        [Fact]
        public void AClosedPlayerStaysQuiet()
        {
            string file = Tone("closed.wav", 0.5);
            var player = new Player { Volume = 0f };
            var events = new Events(player);
            player.Open(file);
            player.Play();
            player.Close();
            Thread.Sleep(1500);
            Assert.Equal(0, events.OpenedCount);
            Assert.False(events.Ended.IsSet);
            Assert.False(events.Failed.IsSet);
            player.Dispose();
            player.Dispose();
        }

        [Fact]
        public void RapidReopeningOnlyAnswersTheLastOpen()
        {
            string a = Tone("a.wav", 2.0), b = Tone("b.wav", 2.0);
            using (var player = new Player { Volume = 0f })
            {
                var events = new Events(player);
                for (int i = 0; i < 40; i++)
                {
                    player.Open(i % 2 == 0 ? a : b, TimeSpan.FromMilliseconds(i * 10));
                    player.Play();
                }
                Assert.True(events.Opened.Wait(5000));
                Thread.Sleep(500);
                Assert.Equal(1, events.OpenedCount);
                Assert.Equal(0, events.FailedCount);
            }
        }

        [Fact]
        public void KeepsPlayingWhenTheDefaultDeviceChanges()
        {
            string file = Tone("move.wav", 1.6);
            using (var player = new Player { Volume = 0f })
            {
                var events = new Events(player);
                player.Open(file);
                player.Play();
                Assert.True(events.Opened.Wait(5000));
                for (int i = 0; i < 3; i++)
                {
                    Devices.Raise();
                    Thread.Sleep(250);
                }
                Assert.True(events.Ended.Wait(8000), "never ended after the device changes");
                Assert.False(events.Failed.IsSet);
            }
        }

        [Theory]
        [InlineData("tone.flac", 1.5)]
        [InlineData("tone.mp3", 1.5)]
        public void PlaysFlacAndMp3ThroughMediaFoundation(string name, double seconds)
        {
            string file = Path.Combine(_dir, name);
            File.Copy(Asset(name), file);
            using (var player = new Player { Volume = 0f })
            {
                var events = new Events(player);
                player.Open(file);
                player.Play();
                Assert.True(events.Opened.Wait(5000) || events.Failed.Wait(1000));
                if (events.Failed.IsSet && NoMediaFoundation(player)) return;
                Assert.True(events.Opened.IsSet, "failed: " + Log.Describe(player.Error));
                Assert.Equal(seconds, player.Length.TotalSeconds, 0);
                Assert.True(events.Ended.Wait(6000), "never ended");
            }
        }

        [Fact]
        public void RadioPlaysATapeOfWaves()
        {
            Player.Outputs = false;
            var album = new List<Track>
            {
                new Track { Path = Tone("01. One.wav", 0.5), Title = "One", Disc = 1, Number = 1, Length = TimeSpan.FromSeconds(0.5) },
                new Track { Path = Tone("02. Two.wav", 0.5), Title = "Two", Disc = 1, Number = 2, Length = TimeSpan.FromSeconds(0.5) },
            };
            var context = new Context();
            SynchronizationContext previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                var radio = new Radio(album, new List<Track>(), 99.9f, 0f);
                radio.ToggleTape();
                var seen = new HashSet<string>();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (watch.Elapsed.TotalSeconds < 8 && seen.Count < 2)
                {
                    context.Run();
                    radio.Tick(0.04f);
                    if (radio.Ready && radio.Now != null) seen.Add(radio.Now.Title);
                    Thread.Sleep(40);
                }
                Assert.Equal(new[] { "One", "Two" }, seen.OrderBy(s => s).ToArray());
                Assert.Equal(0, radio.Errors);
                radio.Dispose();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }

        private sealed class Context : SynchronizationContext
        {
            private readonly Queue<(SendOrPostCallback, object)> _queue = new Queue<(SendOrPostCallback, object)>();

            public override void Post(SendOrPostCallback d, object state)
            {
                lock (_queue) _queue.Enqueue((d, state));
            }

            public void Run()
            {
                while (true)
                {
                    (SendOrPostCallback, object) item;
                    lock (_queue)
                    {
                        if (_queue.Count == 0) return;
                        item = _queue.Dequeue();
                    }
                    item.Item1(item.Item2);
                }
            }
        }
    }
}
