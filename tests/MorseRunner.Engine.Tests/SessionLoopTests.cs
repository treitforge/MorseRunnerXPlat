using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using MorseRunner.Audio;
using MorseRunner.Domain;
using MorseRunner.Engine;

namespace MorseRunner.Engine.Tests;

public sealed class SessionLoopTests
{
    private static readonly ClientId TestClient = new("engine-tests");

    [Fact]
    public async Task NegativeStationIdRateIsRejected()
    {
        await using var engine = new MorseRunnerEngine();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => engine.CreateSessionAsync(
                SessionSettings.CreateDefault(seed: 12_345) with
                {
                    StationIdRate = -1,
                },
                TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(1, 99, 0, 2)]
    [InlineData(1, 99, 5, 2)]
    [InlineData(70, 800, 1, 3)]
    [InlineData(70, 800, 2, 2)]
    public async Task InvalidCustomSerialNumberDigitWidthsAreRejected(
        int minimum,
        int maximum,
        int minimumDigits,
        int maximumDigits)
    {
        await using var engine = new MorseRunnerEngine();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => engine.CreateSessionAsync(
                SessionSettings.CreateDefault(seed: 12_345) with
                {
                    SerialNumberRange = SerialNumberRangeMode.Custom,
                    CustomSerialNumberMinimum = minimum,
                    CustomSerialNumberExclusiveMaximum = maximum,
                    CustomSerialNumberMinimumDigits = minimumDigits,
                    CustomSerialNumberMaximumDigits = maximumDigits,
                },
                TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("scWpx", SerialNumberRangeMode.StartOfContest)]
    [InlineData("scHst", SerialNumberRangeMode.MidContest)]
    public async Task HstModeRejectsInvalidContestOrSerialRange(
        string contestId,
        SerialNumberRangeMode serialNumberRange)
    {
        await using var engine = new MorseRunnerEngine();

        ArgumentException exception = await Assert.ThrowsAsync<ArgumentException>(
            () => engine.CreateSessionAsync(
                new SessionSettings(
                    12_345,
                    new ContestId(contestId),
                    new RunModeId("rmHst"),
                    DurationBlocks: 0)
                {
                    SerialNumberRange = serialNumberRange,
                },
                TestContext.Current.CancellationToken));

        Assert.Contains("HST competition mode requires", exception.Message);
    }

    [Fact]
    public async Task HstModeAcceptsRequiredContestAndSerialRange()
    {
        await using var engine = new MorseRunnerEngine();

        SessionHandle handle = await engine.CreateSessionAsync(
            new SessionSettings(
                12_345,
                new ContestId("scHst"),
                new RunModeId("rmHst"),
                DurationBlocks: 0)
            {
                SerialNumberRange = SerialNumberRangeMode.StartOfContest,
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(SessionState.Ready, handle.State);
    }

    [Fact]
    public async Task SeededSessionAdvancesOnlyOnTheSessionWorker()
    {
        Dictionary<SessionId, NullAudioSink> sinks = [];
        await using MorseRunnerEngine engine = new(
            sessionId =>
            {
                NullAudioSink sink = new();
                sinks.Add(sessionId, sink);
                return sink;
            });
        SessionHandle handle = await engine.CreateSessionAsync(
            SessionSettings.CreateDefault(seed: 12345) with
            {
                StationCall = "W7SST",
                WordsPerMinute = 30,
                PitchHz = 600,
                BandwidthHz = 500,
                Activity = 9,
                DurationBlocks = 0,
                ReceiveSpeedBelowWpm = -1,
                ReceiveSpeedAboveWpm = -1,
            },
            TestContext.Current.CancellationToken);

        CommandResult start = await engine.ExecuteAsync(
            new StartSessionCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient),
            TestContext.Current.CancellationToken);
        Assert.True(
            (await engine.ExecuteAsync(
                new SendOperatorIntentCommand(
                    RequestId.New(),
                    handle.SessionId,
                    TestClient,
                    OperatorIntent.Cq,
                    String.Empty,
                    String.Empty,
                    String.Empty,
                    String.Empty),
                TestContext.Current.CancellationToken)).Accepted);
        CommandResult advance = await engine.ExecuteAsync(
            new AdvanceSimulationCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient,
                BlockCount: 512),
            TestContext.Current.CancellationToken);
        SessionSnapshot snapshot = engine.GetSnapshot(handle.SessionId);

        Assert.True(start.Accepted);
        Assert.True(advance.Accepted);
        Assert.Equal(0, advance.AppliedBlock);
        Assert.Equal(SessionState.Running, snapshot.State);
        Assert.Equal(512, snapshot.SimulationBlock);
        Assert.Equal(512 * SimulationAudioProfile.BlockSize, snapshot.RenderedSamples);
        Assert.NotNull(snapshot.LastCaller);
        Assert.NotEmpty(snapshot.ActiveStations ?? []);
        Assert.Equal(512, sinks[handle.SessionId].BlocksWritten);
        Assert.Equal(
            TimeSpan.FromSeconds(
                512D * SimulationAudioProfile.BlockSize
                / SimulationAudioProfile.SampleRate),
            snapshot.ElapsedSimulationTime);
    }


    [Fact]
    public async Task SameSeedProducesTheSameObservableCallerSequence()
    {
        string? first = await RunSeededScenarioAsync(8675309);
        string? second = await RunSeededScenarioAsync(8675309);

        Assert.Equal(first, second);
    }

    [Fact]
    public async Task AutomaticTimingAdvancesInsideTheSessionLoop()
    {
        await using MorseRunnerEngine engine = new(
            _ => new NullAudioSink(),
            new MorseRunnerEngineOptions
            {
                AutomaticTiming = true,
                BlockPeriod = TimeSpan.FromMilliseconds(1),
            });
        SessionHandle handle = await engine.CreateSessionAsync(
            SessionSettings.CreateDefault(seed: 91),
            TestContext.Current.CancellationToken);
        Assert.True(
            (await engine.ExecuteAsync(
                new StartSessionCommand(
                    RequestId.New(),
                    handle.SessionId,
                    TestClient),
                TestContext.Current.CancellationToken)).Accepted);

        SessionSnapshot? observed = null;
        await foreach (SessionUpdate update in engine.SubscribeAsync(
                           new(handle.SessionId, AfterSequence: 0),
                           TestContext.Current.CancellationToken))
        {
            if (update.Snapshot is { SimulationBlock: >= 3 } snapshot)
            {
                observed = snapshot;
                break;
            }
        }

        Assert.NotNull(observed);
        Assert.True(observed.SimulationBlock >= 3);
        Assert.Equal(SessionState.Running, observed.State);
    }

    [Fact]
    public async Task AutomaticTimingUsesTheDefaultBlockPeriod()
    {
        await using MorseRunnerEngine engine = new(
            _ => new NullAudioSink(),
            new MorseRunnerEngineOptions
            {
                AutomaticTiming = true,
            });
        SessionHandle handle = await engine.CreateSessionAsync(
            SessionSettings.CreateDefault(seed: 73),
            TestContext.Current.CancellationToken);
        var stopwatch = Stopwatch.StartNew();
        await engine.ExecuteAsync(
            new StartSessionCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient),
            TestContext.Current.CancellationToken);

        SessionSnapshot? observed = null;
        await foreach (SessionUpdate update in engine.SubscribeAsync(
                           new(handle.SessionId),
                           TestContext.Current.CancellationToken))
        {
            if (update.Snapshot is { SimulationBlock: >= 8 } snapshot)
            {
                observed = snapshot;
                break;
            }
        }

        stopwatch.Stop();
        Assert.NotNull(observed);
        Assert.InRange(
            stopwatch.Elapsed,
            TimeSpan.FromMilliseconds(280),
            TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void AutomaticClockUsesAbsoluteDeadlinesAndBoundedCatchUp()
    {
        var clock = new AutomaticBlockClock(
            SimulationAudioProfile.SampleRate,
            SimulationAudioProfile.BlockSize,
            maximumCatchUpBlocks: 2);
        long expectedAtSixtySeconds = (long)Math.Floor(
            60d * SimulationAudioProfile.SampleRate
            / SimulationAudioProfile.BlockSize);
        long sampleDriftAtSixtySeconds =
            (60L * SimulationAudioProfile.SampleRate)
            - (expectedAtSixtySeconds * SimulationAudioProfile.BlockSize);

        Assert.Equal(
            1,
            clock.GetDueBlockCount(
                TimeSpan.FromSeconds(
                    (double)SimulationAudioProfile.BlockSize
                    / SimulationAudioProfile.SampleRate),
                renderedBlocks: 0));
        Assert.Equal(
            2,
            clock.GetDueBlockCount(
                TimeSpan.FromSeconds(1),
                renderedBlocks: 0));
        Assert.Equal(
            0,
            clock.GetDueBlockCount(
                TimeSpan.FromSeconds(60),
                renderedBlocks: expectedAtSixtySeconds));
        Assert.Equal(
            1,
            clock.GetDueBlockCount(
                TimeSpan.FromSeconds(60),
                renderedBlocks: expectedAtSixtySeconds - 1));
        Assert.InRange(
            sampleDriftAtSixtySeconds,
            0,
            SimulationAudioProfile.BlockSize - 1);
    }

    [Fact]
    public async Task InvalidStateAndDuplicateRequestConflictAreStable()
    {
        await using MorseRunnerEngine engine = new(_ => new NullAudioSink());
        SessionHandle handle = await engine.CreateSessionAsync(
            SessionSettings.CreateDefault(seed: 7),
            TestContext.Current.CancellationToken);
        RequestId requestId = RequestId.New();
        StartSessionCommand start = new(
            requestId,
            handle.SessionId,
            TestClient);

        CommandResult first = await engine.ExecuteAsync(
            start,
            TestContext.Current.CancellationToken);
        CommandResult repeated = await engine.ExecuteAsync(
            start,
            TestContext.Current.CancellationToken);
        CommandResult conflict = await engine.ExecuteAsync(
            new PauseSessionCommand(
                requestId,
                handle.SessionId,
                TestClient),
            TestContext.Current.CancellationToken);
        CommandResult secondStart = await engine.ExecuteAsync(
            new StartSessionCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient),
            TestContext.Current.CancellationToken);

        Assert.Equal(first, repeated);
        Assert.False(conflict.Accepted);
        Assert.Equal(DomainErrorCodes.DuplicateRequestConflict, conflict.ErrorCode);
        Assert.False(secondStart.Accepted);
        Assert.Equal(DomainErrorCodes.InvalidSessionState, secondStart.ErrorCode);
    }

    [Fact]
    public async Task SubscriptionOutsideRetainedHistoryRequiresResync()
    {
        await using MorseRunnerEngine engine = new(_ => new NullAudioSink());
        SessionHandle handle = await engine.CreateSessionAsync(
            SessionSettings.CreateDefault(seed: 17),
            TestContext.Current.CancellationToken);
        Assert.True(
            (await engine.ExecuteAsync(
                new StartSessionCommand(
                    RequestId.New(),
                    handle.SessionId,
                    TestClient),
                TestContext.Current.CancellationToken)).Accepted);

        for (int index = 0; index < 140; index++)
        {
            Assert.True(
                (await engine.ExecuteAsync(
                    new PauseSessionCommand(
                        RequestId.New(),
                        handle.SessionId,
                        TestClient),
                    TestContext.Current.CancellationToken)).Accepted);
            Assert.True(
                (await engine.ExecuteAsync(
                    new ResumeSessionCommand(
                        RequestId.New(),
                        handle.SessionId,
                        TestClient),
                    TestContext.Current.CancellationToken)).Accepted);
        }

        await using IAsyncEnumerator<SessionUpdate> subscription =
            engine.SubscribeAsync(
                    new(handle.SessionId, AfterSequence: 1),
                    TestContext.Current.CancellationToken)
                .GetAsyncEnumerator(TestContext.Current.CancellationToken);

        Assert.True(await subscription.MoveNextAsync());
        Assert.Equal(
            SessionEventKind.ResyncRequired,
            subscription.Current.Event?.Kind);
        Assert.Equal(
            DomainErrorCodes.ResyncRequired,
            subscription.Current.Event?.Detail);
    }

    [Fact]
    public async Task AudioFailurePausesAtABlockBoundaryAndCanRecover()
    {
        var sink = new RecoverableTestSink();
        await using MorseRunnerEngine engine = new(_ => sink);
        SessionHandle handle = await engine.CreateSessionAsync(
            SessionSettings.CreateDefault(seed: 17),
            TestContext.Current.CancellationToken);
        await engine.ExecuteAsync(
            new StartSessionCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient),
            TestContext.Current.CancellationToken);

        CommandResult advance = await engine.ExecuteAsync(
            new AdvanceSimulationCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient,
                BlockCount: 4),
            TestContext.Current.CancellationToken);
        SessionSnapshot failed = engine.GetSnapshot(handle.SessionId);

        Assert.True(advance.Accepted);
        Assert.Equal(SessionState.Paused, failed.State);
        Assert.Equal(1, failed.SimulationBlock);
        Assert.False(failed.AudioOutputHealthy);

        CommandResult recovery = await engine.ExecuteAsync(
            new RecoverAudioCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient,
                DeviceName: "replacement"),
            TestContext.Current.CancellationToken);
        CommandResult resume = await engine.ExecuteAsync(
            new ResumeSessionCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient),
            TestContext.Current.CancellationToken);

        Assert.True(recovery.Accepted);
        Assert.True(resume.Accepted);
        Assert.Equal("replacement", sink.RecoveredDeviceName);
        Assert.True(engine.GetSnapshot(handle.SessionId).AudioOutputHealthy);
    }

    [Fact]
    public async Task AudioDeviceCanBeSelectedBeforeSessionStart()
    {
        var sink = new RecoverableTestSink();
        await using MorseRunnerEngine engine = new(_ => sink);
        SessionHandle handle = await engine.CreateSessionAsync(
            SessionSettings.CreateDefault(seed: 18),
            TestContext.Current.CancellationToken);

        CommandResult recovery = await engine.ExecuteAsync(
            new RecoverAudioCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient,
                DeviceName: "preferred"),
            TestContext.Current.CancellationToken);

        Assert.True(recovery.Accepted);
        Assert.Equal("preferred", sink.RecoveredDeviceName);
        Assert.Equal(
            SessionState.Ready,
            engine.GetSnapshot(handle.SessionId).State);
    }

    [Fact]
    public async Task QrnIsDeterministicAndChangesRenderedAudio()
    {
        SessionSettings cleanSettings =
            SessionSettings.CreateDefault(seed: 12345) with
            {
                MonitorLevelDb = 0,
                Qsk = true,
            };
        SessionSettings conditionSettings = cleanSettings with
        {
            Qrn = true,
        };

        byte[] clean = await RenderHashAsync(cleanSettings);
        byte[] first = await RenderHashAsync(conditionSettings);
        byte[] second = await RenderHashAsync(conditionSettings);

        Assert.NotEqual(clean, first);
        Assert.Equal(first, second);
    }

    [Fact]
    public async Task QsbDoesNotChangeStationFreeReceiverAudio()
    {
        byte[] clean = await RenderStationFreeHashAsync(
            qsbEnabled: false,
            flutterEnabled: false);
        byte[] qsb = await RenderStationFreeHashAsync(
            qsbEnabled: true,
            flutterEnabled: false);

        Assert.Equal(clean, qsb);
    }

    [Fact]
    public async Task FlutterDoesNotChangeStationFreeReceiverAudio()
    {
        byte[] clean = await RenderStationFreeHashAsync(
            qsbEnabled: false,
            flutterEnabled: false);
        byte[] flutter = await RenderStationFreeHashAsync(
            qsbEnabled: false,
            flutterEnabled: true);

        Assert.Equal(clean, flutter);
    }

    [Fact]
    public async Task QrmDoesNotChangeAudioWhenNoInterfererTriggers()
    {
        byte[] clean = await RenderStationFreeHashAsync(
            qsbEnabled: false,
            flutterEnabled: false,
            qrmEnabled: false,
            blockCount: 1);
        byte[] qrm = await RenderStationFreeHashAsync(
            qsbEnabled: false,
            flutterEnabled: false,
            qrmEnabled: true,
            blockCount: 1);

        Assert.Equal(clean, qrm);
    }

    [Fact]
    public async Task PileupDoesNotAddCallersBeforeTheOperatorCq()
    {
        string? caller = await CallerAfterFiveBlocksAsync(activity: 9);

        Assert.Null(caller);
    }

    private static async Task<string?> RunSeededScenarioAsync(int seed)
    {
        await using MorseRunnerEngine engine = new(_ => new NullAudioSink());
        SessionHandle handle = await engine.CreateSessionAsync(
            SessionSettings.CreateDefault(seed) with { Activity = 9 },
            TestContext.Current.CancellationToken);
        await engine.ExecuteAsync(
            new StartSessionCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient),
            TestContext.Current.CancellationToken);
        await engine.ExecuteAsync(
            new SendOperatorIntentCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient,
                OperatorIntent.Cq,
                String.Empty,
                String.Empty,
                String.Empty,
                String.Empty),
            TestContext.Current.CancellationToken);
        await engine.ExecuteAsync(
            new AdvanceSimulationCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient,
                BlockCount: 512),
            TestContext.Current.CancellationToken);

        return engine.GetSnapshot(handle.SessionId).LastCaller;
    }

    private static async Task<byte[]> RenderHashAsync(SessionSettings settings)
    {
        var sink = new HashingAudioSink();
        await using MorseRunnerEngine engine = new(_ => sink);
        SessionHandle handle = await engine.CreateSessionAsync(
            settings,
            TestContext.Current.CancellationToken);
        await engine.ExecuteAsync(
            new StartSessionCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient),
            TestContext.Current.CancellationToken);
        await engine.ExecuteAsync(
            new AdvanceSimulationCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient,
                BlockCount: 6),
            TestContext.Current.CancellationToken);
        return sink.GetHash();
    }

    private static async Task<byte[]> RenderStationFreeHashAsync(
        bool qsbEnabled,
        bool flutterEnabled,
        bool qrmEnabled = false,
        int blockCount = 2)
    {
        var sink = new HashingAudioSink();
        await using MorseRunnerEngine engine = new(_ => sink);
        SessionSettings settings = new(
            Seed: 12_345,
            new ContestId("scWpx"),
            new RunModeId("rmStop"),
            DurationBlocks: 0)
        {
            StationCall = "W7SST",
            WordsPerMinute = 30,
            PitchHz = 600,
            BandwidthHz = 500,
            Activity = 1,
            Qsk = false,
            Qsb = qsbEnabled,
            Qrm = qrmEnabled,
            Qrn = false,
            Flutter = flutterEnabled,
            Lids = false,
            MonitorLevelDb = 0d,
        };
        SessionHandle handle = await engine.CreateSessionAsync(
            settings,
            TestContext.Current.CancellationToken);
        CommandResult start = await engine.ExecuteAsync(
            new StartSessionCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient),
            TestContext.Current.CancellationToken);
        CommandResult abort = await engine.ExecuteAsync(
            new SendOperatorIntentCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient,
                OperatorIntent.Abort,
                Call: string.Empty,
                Rst: string.Empty,
                Exchange1: string.Empty,
                Exchange2: string.Empty),
            TestContext.Current.CancellationToken);
        CommandResult advance = await engine.ExecuteAsync(
            new AdvanceSimulationCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient,
                BlockCount: blockCount),
            TestContext.Current.CancellationToken);
        SessionSnapshot snapshot = engine.GetSnapshot(handle.SessionId);

        Assert.True(start.Accepted);
        Assert.True(abort.Accepted);
        Assert.True(advance.Accepted);
        Assert.Equal(blockCount, snapshot.SimulationBlock);
        Assert.NotNull(snapshot.ActiveStations);
        Assert.Empty(snapshot.ActiveStations);
        return sink.GetHash();
    }

    private static async Task<string?> CallerAfterFiveBlocksAsync(int activity)
    {
        await using MorseRunnerEngine engine = new(_ => new NullAudioSink());
        SessionHandle handle = await engine.CreateSessionAsync(
            SessionSettings.CreateDefault(seed: 15) with
            {
                Activity = activity,
            },
            TestContext.Current.CancellationToken);
        await engine.ExecuteAsync(
            new StartSessionCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient),
            TestContext.Current.CancellationToken);
        await engine.ExecuteAsync(
            new AdvanceSimulationCommand(
                RequestId.New(),
                handle.SessionId,
                TestClient,
                BlockCount: 5),
            TestContext.Current.CancellationToken);
        return engine.GetSnapshot(handle.SessionId).LastCaller;
    }

    private sealed class HashingAudioSink : IAudioSink
    {
        private readonly IncrementalHash _hash =
            IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public ValueTask InitializeAsync(
            SessionId sessionId,
            AudioStreamFormat format,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public ValueTask WriteAsync(
            ReadOnlyMemory<float> samples,
            long simulationBlock,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _hash.AppendData(MemoryMarshal.AsBytes(samples.Span));
            return ValueTask.CompletedTask;
        }

        public ValueTask CompleteAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public byte[] GetHash() => _hash.GetHashAndReset();

        public ValueTask DisposeAsync()
        {
            _hash.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecoverableTestSink :
        IAudioSink,
        IAudioSinkMetricsSource,
        IRecoverableAudioSink
    {
        private bool _healthy = true;

        public string? RecoveredDeviceName { get; private set; }

        public ValueTask InitializeAsync(
            SessionId sessionId,
            AudioStreamFormat format,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public ValueTask WriteAsync(
            ReadOnlyMemory<float> samples,
            long simulationBlock,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _healthy = false;
            return ValueTask.CompletedTask;
        }

        public ValueTask CompleteAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public AudioSinkMetrics GetMetrics()
        {
            return new(
                QueuedBlocks: 0,
                UnderrunCount: 0,
                DroppedBlockCount: 0,
                IsHealthy: _healthy);
        }

        public ValueTask RecoverAsync(
            string? deviceName,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RecoveredDeviceName = deviceName;
            _healthy = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
