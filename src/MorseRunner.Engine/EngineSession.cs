using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MorseRunner.Domain;
using MorseRunner.Dsp;

namespace MorseRunner.Engine;

internal sealed class EngineSession : IAsyncDisposable
{
    private static readonly (int Begin, int Count)[] SerialNumberBins =
    [
        (0, 344),
        (10, 188),
        (20, 178),
        (30, 164),
        (40, 156),
        (50, 179),
        (60, 149),
        (70, 126),
        (80, 118),
        (90, 124),
        (100, 957),
        (200, 628),
        (300, 368),
        (400, 257),
        (500, 239),
        (600, 150),
        (700, 129),
        (800, 100),
        (900, 65),
        (1_000, 79),
        (1_100, 59),
        (1_200, 47),
        (1_300, 44),
        (1_400, 26),
        (1_500, 28),
        (1_600, 36),
        (1_700, 23),
        (1_800, 25),
        (1_900, 23),
        (2_000, 17),
        (2_100, 24),
        (2_200, 16),
        (2_300, 15),
        (2_400, 7),
        (2_500, 11),
        (2_600, 6),
        (2_700, 11),
        (2_800, 4),
        (2_900, 5),
        (3_000, 6),
        (3_100, 1),
        (3_200, 4),
        (3_300, 6),
        (3_400, 3),
        (3_500, 1),
        (3_600, 2),
        (3_700, 3),
        (3_800, 0),
        (3_900, 1),
        (4_000, 2),
        (4_100, 0),
        (4_200, 0),
        (4_300, 0),
        (4_400, 0),
        (4_500, 0),
        (4_600, 1),
        (4_700, 0),
        (4_800, 0),
        (4_900, 0),
        (5_000, UInt16.MaxValue),
    ];

    private const int CommandCapacity = 256;
    private const int SubscriberCapacity = 64;
    private const int EventHistoryCapacity = 256;
    private const float LocalStationAmplitude = 300_000f;
    private const double QrmTriggerProbability = 0.0002d;
    private readonly Guid _engineEpoch;
    private readonly SessionId _sessionId;
    private readonly SessionSettings _settings;
    private readonly IAudioSink _audioSink;
    private readonly DeterministicRandom _random;
    private readonly RandomEffects _randomEffects;
    private readonly StationReferenceCatalog _stationCatalog;
    private readonly List<SimulatedStation> _stations = [];
    private readonly List<ReceiverSource> _receiverSources;
    private readonly QrnBurstStation[] _qrnBurstPool =
        new QrnBurstStation[QrnBurstStation.MaximumConcurrentStations];
    private readonly QrmStation[] _qrmStationPool;
    private readonly Channel<WorkItem> _commands;
    private readonly Dictionary<RequestId, RequestRecord> _requests = [];
    private readonly List<Subscriber> _subscribers = [];
    private readonly Queue<SessionEvent> _eventHistory = [];
    private readonly object _subscriberGate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource<SessionHandle> _initialized =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly float[] _renderBuffer =
        new float[SimulationAudioProfile.BlockSize];
    private readonly float[] _operatorBuffer =
        new float[SimulationAudioProfile.BlockSize];
    private readonly float[] _receiverReal =
        new float[SimulationAudioProfile.BlockSize];
    private readonly float[] _receiverImaginary =
        new float[SimulationAudioProfile.BlockSize];
    private readonly float[] _qrmEnvelopeBuffer =
        new float[SimulationAudioProfile.BlockSize];
    private readonly MorseToneRenderer _toneRenderer;
    private readonly ReceiverPipeline _receiverPipeline;
    private readonly ReceiverNoiseGenerator _receiverNoiseGenerator;
    private float _monitorGain;
    private readonly bool _automaticTiming;
    private readonly TimeSpan _blockPeriod;
    private readonly AutomaticBlockClock _automaticBlockClock = new(
        SimulationAudioProfile.SampleRate,
        SimulationAudioProfile.BlockSize);
    private readonly Task _worker;
    private PeriodicTimer? _automaticTimer;
    private SessionSnapshot _snapshot;
    private SessionState _state = SessionState.Created;
    private long _revision;
    private long _simulationBlock;
    private long _renderedSamples;
    private long _eventSequence;
    private string? _lastCaller;
    private string? _lastOperatorMessage;
    private PendingOperatorReception? _pendingOperatorReception;
    private PendingQsoConfirmation? _pendingQsoConfirmation;
    private string? _esmSentCall;
    private bool _esmExchangeSent;
    private bool _operatorMessageHasCq;
    private bool _operatorMessageHasThankYou;
    private bool _operatorMessageHasMyCall;
    private bool _continuousActivity;
    private int _noActivityCount;
    private int _currentWordsPerMinute;
    private int _currentBandwidthHz;
    private int _ritOffsetHz;
    private double _currentMonitorLevelDb;
    private bool _qsbEnabled;
    private bool _qskEnabled;
    private float _ritPhase;
    private int _qsoCount;
    private int _qsoCountSinceStationId;
    private int _score;
    private int _nextStationSerial = 1;
    private int _verifiedPoints;
    private readonly HashSet<string> _workedCalls =
        new(StringComparer.Ordinal);
    private readonly SortedSet<string> _verifiedMultipliers =
        new(StringComparer.Ordinal);
    private Qso[] _completedQsos = [];
    private string? _lastLoggedCall;
    private int _disposed;

    public EngineSession(
        Guid engineEpoch,
        SessionId sessionId,
        SessionSettings settings,
        IAudioSink audioSink,
        MorseRunnerEngineOptions options)
    {
        _engineEpoch = engineEpoch;
        _sessionId = sessionId;
        _settings = settings;
        _audioSink = audioSink;
        _automaticTiming = options.AutomaticTiming;
        _blockPeriod = options.BlockPeriod;
        _random = new(settings.Seed);
        _randomEffects = new(_random);
        _stationCatalog = settings.Qrm
            ? StationReferenceCatalog.Load(
                settings.ContestId,
                settings.StationCall)
            : StationReferenceCatalog.Load(settings.ContestId);
        if (settings.Qrm)
        {
            var qrmKeyingProfile = new MorseKeyingProfile(
                SimulationAudioProfile.SampleRate,
                SimulationAudioProfile.BlockSize,
                settings.ContestId.Value == "scSst"
                    ? MorseKeyingMode.SstFarnsworth
                    : MorseKeyingMode.Standard);
            int qrmCapacity =
                QrmStation.CalculateMaximumConcurrentStations(
                    qrmKeyingProfile,
                    _stationCatalog,
                    settings.ContestId,
                    settings.StationCall);
            _qrmStationPool = new QrmStation[qrmCapacity];
            for (int index = 0;
                 index < _qrmStationPool.Length;
                 index++)
            {
                _qrmStationPool[index] =
                    new QrmStation(qrmKeyingProfile);
            }
        }
        else
        {
            _qrmStationPool = [];
        }

        _receiverSources = new(
            checked(
                QrnBurstStation.MaximumConcurrentStations
                + _qrmStationPool.Length));
        _receiverNoiseGenerator = new(_random);
        for (int index = 0; index < _qrnBurstPool.Length; index++)
        {
            _qrnBurstPool[index] = new QrnBurstStation();
        }
        _currentMonitorLevelDb = settings.MonitorLevelDb;
        _monitorGain = CalculateMonitorGain(_currentMonitorLevelDb);
        _currentWordsPerMinute = settings.WordsPerMinute;
        _currentBandwidthHz = settings.BandwidthHz;
        _qsbEnabled = settings.Qsb;
        _qskEnabled = settings.Qsk;
        _toneRenderer = new(
            SimulationAudioProfile.SampleRate,
            SimulationAudioProfile.BlockSize,
            settings.WordsPerMinute,
            settings.PitchHz);
        _receiverPipeline = new(
            SimulationAudioProfile.SampleRate,
            SimulationAudioProfile.BlockSize,
            settings.BandwidthHz,
            settings.PitchHz,
            SimulationAudioProfile.AudioStartupRequestCount);
        _commands = Channel.CreateBounded<WorkItem>(
            new BoundedChannelOptions(CommandCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
            });
        _snapshot = CreateSnapshot();
        _worker = RunAsync();
    }

    public SessionSnapshot Snapshot
    {
        get
        {
            SessionSnapshot snapshot = Volatile.Read(ref _snapshot);
            if (snapshot.State is not (SessionState.Running or SessionState.Paused)
                || _audioSink is not IAudioSinkMetricsSource source)
            {
                return snapshot;
            }

            AudioSinkMetrics metrics = source.GetMetrics();
            return snapshot with
            {
                AudioQueuedBlocks = metrics.QueuedBlocks,
                AudioUnderrunCount = metrics.UnderrunCount,
                AudioDroppedBlockCount = metrics.DroppedBlockCount,
                AudioOutputHealthy = metrics.IsHealthy,
            };
        }
    }

    public IReadOnlyList<Qso> CompletedQsos =>
        Volatile.Read(ref _completedQsos);

    public async Task<SessionHandle> InitializeAsync(
        CancellationToken cancellationToken)
    {
        return await _initialized.Task.WaitAsync(cancellationToken);
    }

    public async Task<CommandResult> ExecuteAsync(
        SessionCommand command,
        CancellationToken cancellationToken)
    {
        TaskCompletionSource<CommandResult> completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        RequestRecord record = new(command, completion);
        lock (_requests)
        {
            if (_requests.TryGetValue(
                    command.RequestId,
                    out RequestRecord? existing))
            {
                if (existing.Command != command)
                {
                    return new(
                        Accepted: false,
                        DomainErrorCodes.DuplicateRequestConflict,
                        "The request ID was already used with a different command.",
                        Snapshot.Revision,
                        Snapshot.SimulationBlock);
                }

                completion = existing.Completion;
            }
            else
            {
                _requests.Add(command.RequestId, record);
                if (!_commands.Writer.TryWrite(new CommandWorkItem(record)))
                {
                    _requests.Remove(command.RequestId);
                    return new(
                        Accepted: false,
                        DomainErrorCodes.CommandQueueFull,
                        "The session command queue is full.",
                        Snapshot.Revision,
                        Snapshot.SimulationBlock);
                }
            }
        }

        return await completion.Task.WaitAsync(cancellationToken);
    }

    public async IAsyncEnumerable<SessionUpdate> SubscribeAsync(
        SessionSubscription subscription,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Channel<SessionUpdate> channel = Channel.CreateBounded<SessionUpdate>(
            new BoundedChannelOptions(SubscriberCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            });
        var subscriber = new Subscriber(channel);
        lock (_subscriberGate)
        {
            long earliestSequence = _eventHistory.Count == 0
                ? _eventSequence + 1
                : _eventHistory.Peek().Sequence;
            bool cannotResume = subscription.AfterSequence > _eventSequence
                || (subscription.AfterSequence > 0
                    && subscription.AfterSequence < earliestSequence - 1);
            if (cannotResume)
            {
                subscriber.MarkResyncRequired();
                channel.Writer.TryComplete();
            }
            else
            {
                foreach (SessionEvent sessionEvent in _eventHistory)
                {
                    if (sessionEvent.Sequence > subscription.AfterSequence
                        && !channel.Writer.TryWrite(
                            SessionUpdate.FromEvent(sessionEvent)))
                    {
                        subscriber.MarkResyncRequired();
                        channel.Writer.TryComplete();
                        break;
                    }
                }

                if (!subscriber.ResyncRequired)
                {
                    if (subscription.AfterSequence == 0)
                    {
                        channel.Writer.TryWrite(
                            SessionUpdate.FromSnapshot(Snapshot));
                    }

                    _subscribers.Add(subscriber);
                }
            }
        }

        try
        {
            while (await channel.Reader.WaitToReadAsync(cancellationToken))
            {
                while (channel.Reader.TryRead(out SessionUpdate? update))
                {
                    yield return update;
                }
            }

            if (subscriber.ResyncRequired)
            {
                yield return CreateResyncUpdate();
            }
        }
        finally
        {
            lock (_subscriberGate)
            {
                _subscribers.Remove(subscriber);
            }
        }
    }

    public async Task CloseAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource<bool> completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_commands.Writer.TryWrite(new CloseWorkItem(completion)))
        {
            throw new InvalidOperationException("Could not enqueue session close.");
        }

        await completion.Task.WaitAsync(cancellationToken);
    }


    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _commands.Writer.TryComplete();
        _lifetime.Cancel();
        StopAutomaticTimer();
        try
        {
            await _worker;
        }
        catch (OperationCanceledException)
        {
        }

        await _audioSink.DisposeAsync();
        _lifetime.Dispose();
    }

    private async Task RunAsync()
    {
        try
        {
            PublishEvent(SessionEventKind.Created, null);
            await _audioSink.InitializeAsync(
                _sessionId,
                AudioStreamFormat.Default,
                _lifetime.Token);
            _state = SessionState.Ready;
            _revision++;
            PublishEvent(SessionEventKind.Ready, null);
            PublishSnapshot();
            _initialized.SetResult(
                new(_sessionId, _engineEpoch, _state, _revision));

            while (await ProcessNextWorkItemOrBlockAsync())
            {
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            _initialized.TrySetCanceled(_lifetime.Token);
        }
        catch (Exception exception)
        {
            _state = SessionState.Faulted;
            _revision++;
            Volatile.Write(
                ref _snapshot,
                CreateSnapshot(exception.Message));
            _initialized.TrySetException(exception);
            FailPendingCommands(exception);
        }
        finally
        {
            StopAutomaticTimer();
            CompleteSubscribers();
        }
    }

    private async Task<bool> ProcessNextWorkItemOrBlockAsync()
    {
        if (_commands.Reader.TryRead(out WorkItem? pending))
        {
            return await ProcessWorkItemAsync(pending);
        }

        if (_automaticTiming && _state == SessionState.Running)
        {
            PeriodicTimer timer = _automaticTimer
                ?? throw new InvalidOperationException(
                    "Automatic timing is running without a block timer.");
            await timer.WaitForNextTickAsync(_lifetime.Token);
            if (_commands.Reader.TryRead(out pending))
            {
                return await ProcessWorkItemAsync(pending);
            }

            int blocksDue = _automaticBlockClock.GetDueBlockCount(
                _simulationBlock);
            if (blocksDue > 0)
            {
                await RenderBlocksAsync(blocksDue);
            }
            PublishSnapshot();
            return true;
        }

        try
        {
            WorkItem workItem = await _commands.Reader.ReadAsync(_lifetime.Token);
            return await ProcessWorkItemAsync(workItem);
        }
        catch (ChannelClosedException)
        {
            return false;
        }
    }

    private async Task<bool> ProcessWorkItemAsync(WorkItem workItem)
    {
        switch (workItem)
        {
            case CommandWorkItem command:
                await ApplyCommandAsync(command.Record);
                return true;
            case CloseWorkItem close:
                ApplyClose(close.Completion);
                return false;
            default:
                throw new InvalidOperationException(
                    $"Unknown work item '{workItem.GetType().Name}'.");
        }
    }

    private async Task ApplyCommandAsync(RequestRecord request)
    {
        SessionCommand command = request.Command;
        if (command.ExpectedRevision is long expected
            && expected != _revision)
        {
            Reject(
                request,
                DomainErrorCodes.StaleRevision,
                $"Expected revision {expected}, current revision is {_revision}.");
            return;
        }

        long appliedBlock = _simulationBlock;
        CommandResult result = command switch
        {
            StartSessionCommand => ApplyStart(),
            PauseSessionCommand => ApplyPause(),
            ResumeSessionCommand => ApplyResume(),
            StopSessionCommand => await ApplyStopAsync(),
            RecoverAudioCommand recover => await ApplyAudioRecoveryAsync(recover),
            AdvanceSimulationCommand advance => await ApplyAdvanceAsync(advance),
            SendOperatorIntentCommand intent => ApplyOperatorIntent(intent),
            ResetOperatorEntryCommand => ApplyResetOperatorEntry(),
            TriggerEnterSendMessageCommand enter =>
                ApplyEnterSendMessage(enter),
            AdjustRadioControlCommand control => ApplyRadioControl(control),
            SetRadioConditionCommand condition =>
                ApplyRadioCondition(condition),
            SetCallerActivityCommand activity =>
                ApplyCallerActivity(activity),
            LogQsoCommand qso => ApplyLogQso(qso),
            ExpireControlLeaseCommand expired => ApplyControlExpired(expired),
            _ => RejectedResult(
                DomainErrorCodes.UnsupportedCapability,
                $"Command '{command.GetType().Name}' is unsupported."),
        };

        if (result.Accepted)
        {
            PublishEvent(
                SessionEventKind.CommandApplied,
                command.GetType().Name);
            PublishSnapshot();
            result = result with
            {
                AppliedRevision = result.AppliedRevision,
                AppliedBlock = appliedBlock,
            };
        }
        else
        {
            PublishEvent(
                SessionEventKind.CommandRejected,
                result.ErrorCode);
        }

        request.Completion.TrySetResult(result);
    }


    private CommandResult ApplyStart()
    {
        if (_state != SessionState.Ready)
        {
            return InvalidState("start");
        }

        _state = SessionState.Running;
        StartAutomaticTimer();
        _revision++;
        PublishEvent(SessionEventKind.Started, null);
        return AcceptedResult();
    }

    private CommandResult ApplyPause()
    {
        if (_state != SessionState.Running)
        {
            return InvalidState("pause");
        }

        _state = SessionState.Paused;
        StopAutomaticTimer();
        _revision++;
        PublishEvent(SessionEventKind.Paused, null);
        return AcceptedResult();
    }

    private CommandResult ApplyResume()
    {
        if (_state != SessionState.Paused)
        {
            return InvalidState("resume");
        }

        _state = SessionState.Running;
        StartAutomaticTimer();
        _revision++;
        PublishEvent(SessionEventKind.Resumed, null);
        return AcceptedResult();
    }

    private async Task<CommandResult> ApplyStopAsync()
    {
        if (_state is not (SessionState.Running or SessionState.Paused))
        {
            return InvalidState("stop");
        }

        _state = SessionState.Stopping;
        StopAutomaticTimer();
        _revision++;
        PublishEvent(SessionEventKind.Stopping, null);
        await _audioSink.CompleteAsync(_lifetime.Token);
        ClearLiveStationState();
        _state = SessionState.Completed;
        _revision++;
        PublishEvent(SessionEventKind.Completed, null);
        return AcceptedResult();
    }

    private async Task<CommandResult> ApplyAdvanceAsync(
        AdvanceSimulationCommand command)
    {
        if (_state != SessionState.Running)
        {
            return InvalidState("advance simulation");
        }

        if (command.BlockCount <= 0)
        {
            return RejectedResult(
                DomainErrorCodes.InvalidSetting,
                "Block count must be positive.");
        }

        long appliedRevision = ++_revision;
        await RenderBlocksAsync(command.BlockCount);

        return new(
            Accepted: true,
            ErrorCode: null,
            Message: null,
            AppliedRevision: appliedRevision,
            AppliedBlock: _simulationBlock);
    }

    private async Task RenderBlocksAsync(int blockCount)
    {
        for (int index = 0; index < blockCount; index++)
        {
            if (_audioSink is IAudioSinkMetricsSource metricsSource
                && !metricsSource.GetMetrics().IsHealthy)
            {
                _state = SessionState.Paused;
                _revision++;
                PublishEvent(
                    SessionEventKind.AudioDeviceFailed,
                    DomainErrorCodes.AudioDeviceUnavailable);
                break;
            }

            bool operatorIsSending = _toneRenderer.HasPendingAudio;
            _toneRenderer.RenderEnvelope(_operatorBuffer);
            bool operatorFinished = operatorIsSending
                && !_toneRenderer.HasPendingAudio;
            PrepareReceiverInput();
            for (int sourceIndex = 0;
                 sourceIndex < _receiverSources.Count;
                 sourceIndex++)
            {
                ReceiverSource source = _receiverSources[sourceIndex];
                if (source.QrnBurst is QrnBurstStation qrnBurst)
                {
                    qrnBurst.MixNextBlock(
                        _receiverReal,
                        _receiverImaginary);
                    continue;
                }

                if (source.QrmStation is QrmStation qrmStation)
                {
                    qrmStation.MixNextBlock(
                        _qrmEnvelopeBuffer,
                        _receiverReal,
                        _receiverImaginary,
                        _ritOffsetHz,
                        _ritPhase);
                    continue;
                }

                SimulatedStation station = source.Caller
                    ?? throw new InvalidOperationException(
                        "The receiver source has no station.");
                station.RenderBlock(
                    _receiverReal,
                    _receiverImaginary,
                    _qsbEnabled,
                    _ritOffsetHz,
                    _ritPhase,
                    mixOutput: _qskEnabled || !operatorIsSending);
            }
            _ritPhase = StationMixer.AdvanceRitPhase(
                _ritPhase,
                SimulationAudioProfile.BlockSize,
                _ritOffsetHz,
                SimulationAudioProfile.SampleRate);
            MixOperatorMonitorIntoReceiver(operatorIsSending);
            _receiverPipeline.Process(
                _receiverReal,
                _receiverImaginary,
                _renderBuffer);
            await _audioSink.WriteAsync(
                _renderBuffer,
                _simulationBlock,
                _lifetime.Token);
            if (operatorFinished)
            {
                CompleteOperatorTransmission();
            }
            TickReceiverSources();
            _simulationBlock++;
            _renderedSamples += SimulationAudioProfile.BlockSize;
            _revision++;

            RemoveFailedStations();
            AddCallersAtCurrentBlock();

            if (_settings.DurationBlocks > 0
                && _simulationBlock >= _settings.DurationBlocks)
            {
                _state = SessionState.Completed;
                StopAutomaticTimer();
                PublishEvent(SessionEventKind.Completed, null);
                await _audioSink.CompleteAsync(_lifetime.Token);
                break;
            }
        }
    }

    private void PrepareReceiverInput()
    {
        bool createBurst = _receiverNoiseGenerator.PrepareInput(
            _receiverReal,
            _receiverImaginary,
            _settings.Qrn);
        if (createBurst)
        {
            AddQrnBurst();
        }

        if (_settings.Qrm
            && _random.NextDouble() < QrmTriggerProbability)
        {
            AddQrmStation();
        }
    }

    private void AddQrnBurst()
    {
        for (int index = 0; index < _qrnBurstPool.Length; index++)
        {
            QrnBurstStation burst = _qrnBurstPool[index];
            if (burst.IsActive)
            {
                continue;
            }

            burst.Activate(_random);
            AddReceiverSource(ReceiverSource.FromQrnBurst(burst));
            return;
        }

        throw new InvalidOperationException(
            "The QRN burst concurrency bound was exceeded.");
    }

    private void AddQrmStation()
    {
        for (int index = 0; index < _qrmStationPool.Length; index++)
        {
            QrmStation station = _qrmStationPool[index];
            if (station.IsActive)
            {
                continue;
            }

            station.Activate(
                _random,
                _randomEffects,
                _stationCatalog,
                _settings.ContestId,
                _settings.RunModeId,
                _settings.StationCall);
            AddReceiverSource(ReceiverSource.FromQrmStation(station));
            return;
        }

        throw new InvalidOperationException(
            "The QRM station concurrency bound was exceeded.");
    }

    private void TickReceiverSources()
    {
        for (int index = _receiverSources.Count - 1; index >= 0; index--)
        {
            ReceiverSource source = _receiverSources[index];
            if (source.Caller is SimulatedStation caller)
            {
                StationBlockTransition transition = caller.Tick();
                if (transition == StationBlockTransition.ReplyStarted)
                {
                    PublishEvent(
                        SessionEventKind.StationReplyStarted,
                        caller.Identity.Callsign
                        + "|"
                        + caller.LastReplyText);
                }
                else if (transition
                    == StationBlockTransition.ReplyCompleted)
                {
                    PublishEvent(
                        SessionEventKind.StationReplyCompleted,
                        caller.Identity.Callsign);
                }

                continue;
            }

            if (source.QrmStation is QrmStation qrmStation)
            {
                if (!qrmStation.Tick(
                        _randomEffects,
                        _settings.ContestId))
                {
                    continue;
                }

                qrmStation.Release();
                RemoveReceiverSourceAt(index);
                continue;
            }

            if (source.QrnBurst is QrnBurstStation qrnBurst
                && qrnBurst.HasRenderedEnvelope)
            {
                qrnBurst.Release();
                RemoveReceiverSourceAt(index);
            }
        }
    }

    private void AddReceiverSource(ReceiverSource source)
    {
        if (_receiverSources.Count == _receiverSources.Capacity)
        {
            throw new InvalidOperationException(
                "The reserved receiver-source capacity was exhausted.");
        }

        _receiverSources.Add(source);
    }

    private void ReserveReceiverCapacityForCaller()
    {
        int requiredCapacity = checked(
            _stations.Count
            + 1
            + QrnBurstStation.MaximumConcurrentStations
            + _qrmStationPool.Length);
        if (_receiverSources.Capacity >= requiredCapacity)
        {
            return;
        }

        _receiverSources.Capacity = Math.Max(
            requiredCapacity,
            checked(_receiverSources.Capacity * 2));
    }

    private void RemoveReceiverSource(SimulatedStation caller)
    {
        for (int index = _receiverSources.Count - 1; index >= 0; index--)
        {
            if (ReferenceEquals(
                    _receiverSources[index].Caller,
                    caller))
            {
                RemoveReceiverSourceAt(index);
                return;
            }
        }

        throw new InvalidOperationException(
            "The caller was absent from the receiver source order.");
    }

    private void RemoveReceiverSourceAt(int index)
    {
        _receiverSources.RemoveAt(index);
    }

    private void MixOperatorMonitorIntoReceiver(bool operatorIsSending)
    {
        if (!operatorIsSending)
        {
            return;
        }

        if (!_qskEnabled)
        {
            for (int index = 0; index < _operatorBuffer.Length; index++)
            {
                float localMonitor = LocalStationAmplitude
                    * _monitorGain
                    * _operatorBuffer[index];
                _receiverReal[index] = localMonitor;
                _receiverImaginary[index] = localMonitor;
            }

            return;
        }

        float receiverGain = 1f;
        for (int index = 0; index < _operatorBuffer.Length; index++)
        {
            float normalizedMonitor =
                _monitorGain * _operatorBuffer[index];
            float maximumReceiverGain = 1f - normalizedMonitor;
            receiverGain = receiverGain > maximumReceiverGain
                ? maximumReceiverGain
                : (receiverGain * 0.997f) + 0.003f;
            float localMonitor =
                LocalStationAmplitude * normalizedMonitor;
            _receiverReal[index] = localMonitor
                + (receiverGain * _receiverReal[index]);
            _receiverImaginary[index] = localMonitor
                + (receiverGain * _receiverImaginary[index]);
        }
    }

    private static float CalculateMonitorGain(double monitorLevelDb)
    {
        float sliderValue = Math.Clamp(
            ((float)monitorLevelDb / 60f) + 1f,
            0f,
            1f);
        float gain = (float)Math.Pow(10d, (sliderValue - 1f) * 3f);
        if (sliderValue < 0.05f)
        {
            gain *= sliderValue * 60f;
        }

        return gain;
    }

    private async Task<CommandResult> ApplyAudioRecoveryAsync(
        RecoverAudioCommand command)
    {
        if (_state is not (SessionState.Ready or SessionState.Paused))
        {
            return InvalidState("recover audio");
        }

        if (_audioSink is not IRecoverableAudioSink recoverable)
        {
            return RejectedResult(
                DomainErrorCodes.UnsupportedCapability,
                "The configured audio sink does not support recovery.");
        }

        try
        {
            await recoverable.RecoverAsync(
                command.DeviceName,
                _lifetime.Token);
        }
        catch (Exception exception)
        {
            return RejectedResult(
                DomainErrorCodes.AudioDeviceUnavailable,
                exception.Message);
        }

        _revision++;
        PublishEvent(SessionEventKind.AudioDeviceRecovered, command.DeviceName);
        return AcceptedResult();
    }

    private CommandResult ApplyOperatorIntent(
        SendOperatorIntentCommand command)
    {
        if (_state != SessionState.Running)
        {
            return InvalidState("send an operator message");
        }

        string normalizedCall = NormalizeOperatorCall(command.Call);
        string message = command.Intent switch
        {
            OperatorIntent.Cq => ComposeCqMessage(),
            OperatorIntent.Exchange => ContestQsoRules.ComposeOwnExchange(
                _settings.ContestId,
                _settings.StationCall,
                _qsoCount + 1,
                _settings.OperatorExchange),
            OperatorIntent.ThankYou => ComposeThankYouMessage(),
            OperatorIntent.MyCall => _settings.StationCall,
            OperatorIntent.HisCall => normalizedCall,
            OperatorIntent.Before => "QSO B4",
            OperatorIntent.Question => "?",
            OperatorIntent.Nil => "NIL",
            OperatorIntent.NumberQuestion => "NR?",
            OperatorIntent.Abort => string.Empty,
            _ => throw new InvalidOperationException(
                $"Unknown operator intent '{command.Intent}'."),
        };
        LoadOperatorMessage(message, [command.Intent]);
        BeginOperatorTransmission(command.Intent, normalizedCall);
        if (command.Intent == OperatorIntent.HisCall)
        {
            _esmSentCall = normalizedCall;
        }
        else if (command.Intent == OperatorIntent.Exchange)
        {
            _esmExchangeSent = true;
        }
        else if (command.Intent == OperatorIntent.Abort)
        {
            _esmSentCall = null;
            _esmExchangeSent = false;
        }

        _revision++;
        return AcceptedResult();
    }

    private CommandResult ApplyResetOperatorEntry()
    {
        if (_state != SessionState.Running)
        {
            return InvalidState("reset the operator entry");
        }

        _esmSentCall = null;
        _esmExchangeSent = false;
        _revision++;
        return AcceptedResult();
    }

    private CommandResult ApplyEnterSendMessage(
        TriggerEnterSendMessageCommand command)
    {
        if (_state != SessionState.Running)
        {
            return InvalidState("trigger Enter Sends Message");
        }

        QsoEntrySnapshot entry = command.Entry with
        {
            Call = NormalizeOperatorCall(command.Entry.Call),
        };
        TriggerEnterSendMessageCommand normalizedCommand = command with
        {
            Entry = entry,
        };
        if (entry.Call.Length == 0)
        {
            string cqMessage = ComposeCqMessage();
            _esmSentCall = null;
            _esmExchangeSent = false;
            SendEsmMessages(
                normalizedCommand,
                [(OperatorIntent.Cq, cqMessage)]);
            _revision++;
            return AcceptedResult(
                CreateEnterResult(
                    EnterSendMessageOutcome.SendCq,
                    [cqMessage],
                    EntryFocusTarget.Call));
        }

        bool callWasSent = StringComparer.Ordinal.Equals(
            _esmSentCall,
            entry.Call);
        bool exchangeWasSent = _esmExchangeSent;
        bool validCall = !entry.Call.Contains('?')
            && CqWpxContestRules.NormalizeCall(entry.Call).Length >= 3;
        ReceivedEntryState received =
            ContestQsoRules.GetReceivedEntryState(
                _settings.ContestId,
                entry);
        List<(OperatorIntent Intent, string Message)> messages = [];

        if (!callWasSent
            || (!exchangeWasSent && !received.SecondPresent))
        {
            messages.Add((OperatorIntent.HisCall, entry.Call));
        }

        if (!exchangeWasSent && validCall)
        {
            messages.Add(
                (
                    OperatorIntent.Exchange,
                    ContestQsoRules.ComposeOwnExchange(
                        _settings.ContestId,
                        _settings.StationCall,
                        _qsoCount + 1,
                        _settings.OperatorExchange)
                ));
        }

        if (exchangeWasSent && !received.IsComplete)
        {
            messages.Add((OperatorIntent.Question, "?"));
        }

        if (received.IsComplete && (callWasSent || exchangeWasSent))
        {
            LogQsoCommand logCommand = new(
                command.RequestId,
                command.SessionId,
                command.ClientId,
                entry.Call,
                entry.Rst,
                entry.Exchange1,
                entry.Exchange2,
                command.ExpectedRevision);
            ContestQsoEvaluation evaluation = ContestQsoRules.EvaluateReceived(
                _settings.ContestId,
                _settings.StationCall,
                logCommand);
            if (!validCall || !evaluation.Validation.IsValid)
            {
                string error = validCall
                    ? evaluation.Validation.Error
                    : "Invalid callsign";
                return RejectedResult(
                    DomainErrorCodes.InvalidSetting,
                    error,
                    CreateEnterResult(
                        EnterSendMessageOutcome.RejectEntry,
                        [],
                        FocusForValidationError(error, received),
                        selectQuestionMark:
                            entry.Call.Contains('?')));
            }

            messages.Add(
                (OperatorIntent.ThankYou, ComposeThankYouMessage()));
            SendEsmMessages(normalizedCommand, messages);
            CommandResult logged = ApplyLogQsoCore(logCommand, evaluation);
            return logged with
            {
                EnterSendMessage = CreateEnterResult(
                    EnterSendMessageOutcome.CompleteAndLogQso,
                    messages.Select(item => item.Message).ToArray(),
                    EntryFocusTarget.Call,
                    clearEntry: true),
            };
        }

        SendEsmMessages(normalizedCommand, messages);
        _revision++;
        EnterSendMessageOutcome outcome = messages.Any(
            item => item.Intent == OperatorIntent.Question)
                ? EnterSendMessageOutcome.RequestExchangeRepeat
                : messages.Any(
                    item => item.Intent == OperatorIntent.Exchange)
                    ? EnterSendMessageOutcome.SendCallAndExchange
                    : EnterSendMessageOutcome.SendEnteredCall;
        EntryFocusTarget focusTarget = entry.Call.Contains('?')
            ? EntryFocusTarget.Call
            : _settings.ContestId.Value == "scWpx"
                ? EntryFocusTarget.Exchange1
                : validCall
                    ? received.MissingFocusTarget
                    : EntryFocusTarget.Call;
        return AcceptedResult(
            CreateEnterResult(
                outcome,
                messages.Select(item => item.Message).ToArray(),
                focusTarget,
                selectQuestionMark:
                    entry.Call.Contains('?')));
    }

    private void SendEsmMessages(
        TriggerEnterSendMessageCommand command,
        List<(OperatorIntent Intent, string Message)> messages)
    {
        if (messages.Count == 0)
        {
            return;
        }

        string combined = String.Join(
            ' ',
            messages.Select(item => item.Message));
        LoadOperatorMessage(
            combined,
            messages.Select(item => item.Intent));
        BeginOperatorTransmission(
            messages.Aggregate(
                StationMessage.None,
                static (current, message) => current | ToStationMessage(message.Intent)),
            command.Entry.Call);
        foreach ((OperatorIntent intent, _) in messages)
        {
            if (intent == OperatorIntent.HisCall)
            {
                _esmSentCall = command.Entry.Call;
            }
            else if (intent == OperatorIntent.Exchange)
            {
                _esmExchangeSent = true;
            }
        }
    }

    private static EntryFocusTarget FocusForValidationError(
        string error,
        ReceivedEntryState received)
    {
        if (error.Contains("callsign", StringComparison.OrdinalIgnoreCase))
        {
            return EntryFocusTarget.Call;
        }

        if (error.Contains("RST", StringComparison.OrdinalIgnoreCase))
        {
            return EntryFocusTarget.Rst;
        }

        return received.MissingFocusTarget;
    }

    private static EnterSendMessageResult CreateEnterResult(
        EnterSendMessageOutcome outcome,
        IReadOnlyList<string> sentMessages,
        EntryFocusTarget focusTarget,
        bool selectQuestionMark = false,
        bool clearEntry = false) =>
        new(
            outcome,
            sentMessages,
            focusTarget,
            selectQuestionMark,
            clearEntry);

    private void BeginOperatorTransmission(
        OperatorIntent intent,
        string copiedCall)
    {
        BeginOperatorTransmission(ToStationMessage(intent), copiedCall);
    }

    private void BeginOperatorTransmission(
        StationMessage message,
        string copiedCall)
    {
        if (message == StationMessage.None)
        {
            _pendingOperatorReception = null;
            return;
        }

        _pendingOperatorReception = new(message, copiedCall);
        foreach (SimulatedStation station in _stations)
        {
            station.ReceiveOperatorStarted();
        }
    }

    private void CompleteStationReception()
    {
        PendingOperatorReception? reception = _pendingOperatorReception;
        _pendingOperatorReception = null;
        if (reception is null)
        {
            return;
        }

        int bestConfidence = 1;
        if ((reception.Message & StationMessage.HisCall) != 0)
        {
            foreach (SimulatedStation station in _stations)
            {
                station.Operator.MatchCall(reception.CopiedCall);
                bestConfidence = Math.Max(
                    bestConfidence,
                    station.Operator.CallConfidence);
            }
        }

        foreach (SimulatedStation station in _stations.ToArray())
        {
            station.ReceiveOperatorFinished(
                reception.Message,
                reception.CopiedCall,
                bestConfidence,
                allowLidErrors: true);
        }

        ConfirmPendingQso();
    }

    private static StationMessage ToStationMessage(OperatorIntent intent) =>
        intent switch
        {
            OperatorIntent.Cq => StationMessage.Cq,
            OperatorIntent.Exchange => StationMessage.Number,
            OperatorIntent.ThankYou => StationMessage.ThankYou,
            OperatorIntent.MyCall => StationMessage.MyCall,
            OperatorIntent.HisCall => StationMessage.HisCall,
            OperatorIntent.Before => StationMessage.Before,
            OperatorIntent.Question => StationMessage.Question,
            OperatorIntent.Nil => StationMessage.Nil,
            OperatorIntent.NumberQuestion => StationMessage.Question,
            OperatorIntent.Abort => StationMessage.None,
            _ => throw new InvalidOperationException(
                $"Unknown operator intent '{intent}'."),
        };

    private static string NormalizeOperatorCall(string call) =>
        call.ToUpperInvariant();

    private string ComposeCqMessage()
    {
        return _settings.ContestId.Value switch
        {
            "scCwt" => $"CQ CWT {_settings.StationCall}",
            "scFieldDay" => $"CQ FD {_settings.StationCall}",
            "scSst" => $"CQ SST {_settings.StationCall}",
            "scArrlSS" => $"CQ SS {_settings.StationCall}",
            _ => $"CQ {_settings.StationCall} TEST",
        };
    }

    private string ComposeThankYouMessage()
    {
        if (_settings.ContestId.Value == "scSst")
        {
            return $"TU {_settings.StationCall}";
        }

        bool stationIdEligible = _settings.RunModeId.Value
            is "rmPileup" or "rmWpx";
        return stationIdEligible
            && _settings.StationIdRate > 0
            && _qsoCountSinceStationId >= _settings.StationIdRate - 1
                ? $"TU {_settings.StationCall}"
                : "TU";
    }

    private void LoadOperatorMessage(
        string message,
        IEnumerable<OperatorIntent> intents)
    {
        _operatorMessageHasCq = false;
        _operatorMessageHasThankYou = false;
        _operatorMessageHasMyCall = false;
        foreach (OperatorIntent intent in intents)
        {
            _operatorMessageHasCq |= intent == OperatorIntent.Cq;
            _operatorMessageHasThankYou |=
                intent == OperatorIntent.ThankYou;
            _operatorMessageHasMyCall |= intent == OperatorIntent.MyCall;
        }

        _toneRenderer.LoadMessage(message);
        _lastOperatorMessage = message;
    }

    private void CompleteOperatorTransmission()
    {
        bool hasCq = _operatorMessageHasCq;
        bool hasThankYou = _operatorMessageHasThankYou;
        bool hasMyCall = _operatorMessageHasMyCall;
        CompleteStationReception();

        AddCallersForCompletedOperatorTransmission(
            hasCq,
            hasThankYou,
            hasMyCall);

        if (hasCq
            || (hasThankYou
                && _qsoCountSinceStationId
                    >= _settings.StationIdRate))
        {
            _qsoCountSinceStationId = 0;
        }

        _operatorMessageHasCq = false;
        _operatorMessageHasThankYou = false;
        _operatorMessageHasMyCall = false;
    }

    private void AddCallersAtCurrentBlock()
    {
        OperatorRunMode runMode = ToOperatorRunMode(_settings.RunModeId);
        int activeCount = _stations.Count(station => !station.IsComplete);
        int maximumCallers = runMode == OperatorRunMode.SingleCall
            ? 1
            : Math.Max(1, _settings.Activity);
        if (activeCount >= maximumCallers)
        {
            return;
        }

        int callerInterval = Math.Max(2, 13 - _settings.Activity);
        int callersToAdd = runMode switch
        {
            OperatorRunMode.Hst => maximumCallers - activeCount,
            OperatorRunMode.SingleCall when _simulationBlock % callerInterval == 0 => 1,
            _ => 0,
        };
        for (int index = 0; index < callersToAdd; index++)
        {
            AddCaller(runMode);
        }
    }

    private void AddCallersForCompletedOperatorTransmission(
        bool hasCq,
        bool hasThankYou,
        bool hasMyCall)
    {
        OperatorRunMode runMode = ToOperatorRunMode(_settings.RunModeId);
        if (runMode is OperatorRunMode.Stop
            or OperatorRunMode.SingleCall
            or OperatorRunMode.Hst
            || (!hasCq && !hasThankYou && !hasMyCall))
        {
            return;
        }

        int activeCount = _stations.Count(station => !station.IsComplete);
        if (!hasCq && activeCount > 0)
        {
            activeCount--;
        }

        int callerCount = Math.Max(
            0,
            _randomEffects.Poisson(_settings.Activity / 2f) - activeCount);
        if (callerCount == 0)
        {
            _noActivityCount++;
            if (_continuousActivity || _noActivityCount > 2)
            {
                callerCount = 1;
                _noActivityCount = 0;
            }
        }
        else
        {
            _noActivityCount = 0;
        }

        int capacity = Math.Max(1, _settings.Activity) - activeCount;
        for (int index = 0; index < Math.Min(callerCount, capacity); index++)
        {
            AddCaller(runMode);
        }
    }

    private SimulatedStation? AddCaller(
        OperatorRunMode runMode,
        Func<int, StationIdentity>? identityOverride = null,
        Action<int, SimulatedStation>? candidateObserver = null,
        bool prepareForArrival = true)
    {
        SimulatedStation? station = null;
        for (int attempt = 0; attempt < 10; attempt++)
        {
            int attemptNumber = attempt + 1;
            SimulatedStation candidate =
                SimulatedStation.CreateCandidate(
                    () =>
                    {
                        if (identityOverride is not null)
                        {
                            return identityOverride(attemptNumber);
                        }

                        int serialNumber = CreateStationSerialNumber();
                        return _stationCatalog.Pick(
                            _random,
                            _settings.ContestId,
                            serialNumber);
                    },
                    () => CreateStationWordsPerMinute(runMode),
                    _random,
                    _randomEffects,
                    runMode,
                    _settings.Lids,
                    sweepstakes:
                        _settings.ContestId.Value == "scArrlSS",
                    _settings.Flutter,
                    _settings.ContestId,
                    _settings.SerialNumberRange,
                    _settings.CustomSerialNumberMinimum,
                    _settings.CustomSerialNumberMinimumDigits);
            candidateObserver?.Invoke(attemptNumber, candidate);

            if (attemptNumber == 10
                || !CallsignExists(candidate.Identity.Callsign))
            {
                station = candidate;
                break;
            }
        }

        if (station is null)
        {
            return null;
        }

        if (prepareForArrival)
        {
            station.PrepareReadyCaller();
        }

        ReserveReceiverCapacityForCaller();
        _stations.Add(station);
        AddReceiverSource(ReceiverSource.FromCaller(station));
        _lastCaller = station.Identity.Callsign;
        PublishEvent(
            SessionEventKind.CallerJoined,
            station.Identity.Callsign);
        return station;
    }

    private bool CallsignExists(string callsign)
    {
        if (_stations.Any(
                station => station.Identity.Callsign.Equals(
                    callsign,
                    StringComparison.Ordinal)))
        {
            return true;
        }

        for (int index = _receiverSources.Count - 1;
             index >= 0;
             index--)
        {
            QrmStation? qrm = _receiverSources[index].QrmStation;
            if (qrm is not null
                && qrm.IsActive
                && StringComparer.Ordinal.Equals(
                    qrm.MyCall,
                    callsign))
            {
                return true;
            }
        }

        return false;
    }

    private int CreateStationWordsPerMinute(OperatorRunMode runMode)
    {
        if (runMode == OperatorRunMode.Hst)
        {
            return _settings.WordsPerMinute;
        }

        if (_settings.ReceiveSpeedBelowWpm == -1
            && _settings.ReceiveSpeedAboveWpm == -1)
        {
            return Math.Max(
                10,
                (int)Math.Round(
                    _settings.WordsPerMinute
                    * 0.5d
                    * (1d + _random.NextDouble()),
                    MidpointRounding.ToEven));
        }

        return (int)Math.Round(
            _settings.WordsPerMinute
            - _settings.ReceiveSpeedBelowWpm
            + ((_settings.ReceiveSpeedBelowWpm
                + _settings.ReceiveSpeedAboveWpm)
                * _random.NextDouble()),
            MidpointRounding.ToEven);
    }

    private int CreateStationSerialNumber()
    {
        int serialNumber = _settings.SerialNumberRange switch
        {
            SerialNumberRangeMode.StartOfContest => _nextStationSerial,
            SerialNumberRangeMode.MidContest =>
                CreateDistributedSerialNumber(firstBin: 5, lastBin: 13),
            SerialNumberRangeMode.EndOfContest =>
                CreateDistributedSerialNumber(firstBin: 14, lastBin: 58),
            SerialNumberRangeMode.Custom =>
                _settings.CustomSerialNumberMinimum
                + _random.Next(
                    _settings.CustomSerialNumberExclusiveMaximum
                    - _settings.CustomSerialNumberMinimum),
            _ => throw new InvalidOperationException(
                $"Unknown serial-number range '{_settings.SerialNumberRange}'."),
        };
        _nextStationSerial++;
        return serialNumber;
    }

    private int CreateDistributedSerialNumber(int firstBin, int lastBin)
    {
        int total = 0;
        for (int index = firstBin; index <= lastBin; index++)
        {
            total += SerialNumberBins[index].Count;
        }

        int selectedCount = _random.Next(total) + 1;
        int cumulative = 0;
        for (int index = firstBin; index <= lastBin; index++)
        {
            cumulative += SerialNumberBins[index].Count;
            if (selectedCount <= cumulative)
            {
                int begin = SerialNumberBins[index].Begin;
                int width = SerialNumberBins[index + 1].Begin - begin;
                return begin + _random.Next(width);
            }
        }

        throw new InvalidOperationException(
            "The serial-number distribution did not select a bin.");
    }

    private void RemoveFailedStations()
    {
        for (int index = _stations.Count - 1; index >= 0; index--)
        {
            if (_stations[index].Operator.State != OperatorState.Failed)
            {
                continue;
            }

            SimulatedStation station = _stations[index];
            RemoveReceiverSource(station);
            _stations.RemoveAt(index);
            PublishEvent(
                SessionEventKind.CallerLeft,
                station.Identity.Callsign + "|failed");
        }
    }

    private static OperatorRunMode ToOperatorRunMode(RunModeId runModeId)
    {
        return runModeId.Value switch
        {
            "rmStop" => OperatorRunMode.Stop,
            "rmPileup" => OperatorRunMode.Pileup,
            "rmSingle" => OperatorRunMode.SingleCall,
            "rmWpx" => OperatorRunMode.Wpx,
            "rmHst" => OperatorRunMode.Hst,
            _ => throw new InvalidOperationException(
                $"Unknown run mode '{runModeId.Value}'."),
        };
    }

    private CommandResult ApplyRadioControl(
        AdjustRadioControlCommand command)
    {
        if (_state is not (SessionState.Running or SessionState.Paused))
        {
            return InvalidState("adjust a radio control");
        }

        switch (command.Control)
        {
            case RadioControl.Rit:
                _ritOffsetHz = Math.Clamp(
                    _ritOffsetHz + command.Delta,
                    -500,
                    500);
                break;
            case RadioControl.Bandwidth:
                if (ToOperatorRunMode(_settings.RunModeId) == OperatorRunMode.Hst)
                {
                    return AcceptedResult();
                }

                _currentBandwidthHz = Math.Clamp(
                    _currentBandwidthHz + command.Delta,
                    100,
                    1_000);
                _receiverPipeline.SetBandwidth(_currentBandwidthHz);
                break;
            case RadioControl.Speed:
                _currentWordsPerMinute = Math.Clamp(
                    _currentWordsPerMinute + command.Delta,
                    10,
                    120);
                _toneRenderer.SetWordsPerMinute(_currentWordsPerMinute);
                break;
            case RadioControl.MonitorLevel:
                _currentMonitorLevelDb = Math.Clamp(
                    _currentMonitorLevelDb + command.Delta,
                    -60d,
                    0d);
                _monitorGain = CalculateMonitorGain(
                    _currentMonitorLevelDb);
                break;
            default:
                return RejectedResult(
                    DomainErrorCodes.InvalidSetting,
                    $"Unknown radio control '{command.Control}'.");
        }

        _revision++;
        return AcceptedResult();
    }

    private CommandResult ApplyRadioCondition(
        SetRadioConditionCommand command)
    {
        if (_state is not (SessionState.Running or SessionState.Paused))
        {
            return InvalidState("set a radio condition");
        }

        switch (command.Condition)
        {
            case RadioCondition.Qsb:
                _qsbEnabled = command.Enabled;
                break;
            case RadioCondition.Qsk:
                _qskEnabled = command.Enabled;
                break;
            default:
                return RejectedResult(
                    DomainErrorCodes.InvalidSetting,
                    $"Unknown radio condition '{command.Condition}'.");
        }

        _revision++;
        return AcceptedResult();
    }

    private CommandResult ApplyCallerActivity(
        SetCallerActivityCommand command)
    {
        if (_state is not (SessionState.Running or SessionState.Paused))
        {
            return InvalidState("set caller activity");
        }

        _continuousActivity = command.Continuous;
        _revision++;
        return AcceptedResult();
    }

    private CommandResult ApplyLogQso(LogQsoCommand command)
    {
        if (_state != SessionState.Running)
        {
            return InvalidState("log a QSO");
        }

        ContestQsoEvaluation evaluation = ContestQsoRules.EvaluateReceived(
            _settings.ContestId,
            _settings.StationCall,
            command);
        if (!evaluation.Validation.IsValid)
        {
            return RejectedResult(
                DomainErrorCodes.InvalidSetting,
                evaluation.Validation.Error);
        }

        return ApplyLogQsoCore(command, evaluation);
    }

    private CommandResult ApplyLogQsoCore(
        LogQsoCommand command,
        ContestQsoEvaluation evaluation)
    {
        _pendingQsoConfirmation = null;
        SimulatedStation? completedStation = FindCompletedStation(
            evaluation.Call);
        bool duplicate = _workedCalls.Contains(evaluation.Call);
        QsoErrorEvaluation errors = DetermineLogErrors(
            evaluation,
            command,
            completedStation,
            duplicate);
        LogError exchangeError = errors.Overall;

        if (!duplicate && exchangeError == LogError.None)
        {
            RegisterVerifiedQso(evaluation);
        }

        _qsoCount++;
        _qsoCountSinceStationId++;
        _lastLoggedCall = evaluation.Call;
        _lastCaller = _lastLoggedCall;
        StationIdentity? truth = completedStation?.Identity;
        Qso qso = new()
        {
            Timestamp = DateTimeOffset.UnixEpoch
                + TimeSpan.FromSeconds(
                    (double)_renderedSamples / SimulationAudioProfile.SampleRate),
            Call = _lastLoggedCall,
            TrueCall = truth?.Callsign ?? string.Empty,
            RawCallsign = command.Call,
            Rst = evaluation.Rst,
            TrueRst = truth is null ? 0 : ParseRst(truth.Rst),
            Number = evaluation.Number,
            TrueNumber = truth?.Number ?? 0,
            Precedence = evaluation.Precedence,
            TruePrecedence = truth?.Precedence ?? string.Empty,
            Check = evaluation.Check,
            TrueCheck = truth?.Check ?? 0,
            Section = evaluation.Section,
            TrueSection = truth?.Section ?? string.Empty,
            Exchange1 = command.Exchange1,
            TrueExchange1 = truth?.Exchange1 ?? string.Empty,
            Exchange2 = command.Exchange2,
            TrueExchange2 = truth?.Exchange2 ?? string.Empty,
            Prefix = evaluation.Prefix,
            Multiplier = evaluation.Multiplier,
            Points = exchangeError is LogError.None or LogError.Duplicate
                ? evaluation.Points
                : 0,
            IsDuplicate = duplicate,
            AwaitingStationConfirmation = false,
            ExchangeError = exchangeError,
            Exchange1Error = errors.Exchange1,
            Exchange1SecondaryError = errors.Exchange1Secondary,
            Exchange2Error = errors.Exchange2,
            Exchange2SecondaryError = errors.Exchange2Secondary,
            ErrorText = errors.ErrorText,
            ColumnErrorFlags = CreateColumnErrorFlags(errors),
        };
        bool awaitingStationConfirmation = completedStation is null
            && HasEligibleLiveStation(evaluation.Call);
        if (awaitingStationConfirmation)
        {
            qso = qso with { AwaitingStationConfirmation = true };
        }

        Qso[] current = _completedQsos;
        Qso[] next = new Qso[current.Length + 1];
        Array.Copy(current, next, current.Length);
        next[^1] = qso;
        Volatile.Write(ref _completedQsos, next);
        if (awaitingStationConfirmation)
        {
            _pendingQsoConfirmation = new(
                next.Length - 1,
                command,
                evaluation);
        }

        if (completedStation is not null)
        {
            RemoveReceiverSource(completedStation);
            _stations.Remove(completedStation);
        }
        _esmSentCall = null;
        _esmExchangeSent = false;
        _revision++;
        PublishEvent(
            SessionEventKind.QsoLogged,
            qso.Call + "|" + (
                awaitingStationConfirmation
                    ? "PENDING"
                    : qso.ErrorText.Trim()));
        return AcceptedResult();
    }

    private SimulatedStation? FindCompletedStation(string call)
    {
        CompletedStationMatch[] stationMatches = _stations
            .Select(
                (station, index) =>
                {
                    CallMatch match = station.Operator.MatchCall(call);
                    return new CompletedStationMatch(
                        station,
                        index,
                        match,
                        station.Operator.CallConfidence);
                })
            .ToArray();
        int bestCallConfidence = stationMatches.Length == 0
            ? 1
            : Math.Max(
                1,
                stationMatches.Max(candidate => candidate.CallConfidence));
        return stationMatches
            .Where(
                candidate => candidate.Station.Operator.State == OperatorState.Done
                    && (candidate.Match == CallMatch.Yes
                        || (candidate.Match == CallMatch.Almost
                            && candidate.CallConfidence >= bestCallConfidence)))
            .OrderByDescending(candidate => candidate.CallConfidence)
            .ThenByDescending(candidate => candidate.Index)
            .Select(candidate => candidate.Station)
            .FirstOrDefault();
    }

    private bool HasEligibleLiveStation(string call) =>
        _stations.Any(
            station => station.Operator.MatchCall(call)
                is CallMatch.Yes or CallMatch.Almost);

    private void ConfirmPendingQso()
    {
        PendingQsoConfirmation? pending = _pendingQsoConfirmation;
        if (pending is null)
        {
            return;
        }

        SimulatedStation? completedStation = FindCompletedStation(
            pending.Evaluation.Call);
        if (completedStation is null)
        {
            return;
        }

        Qso[] current = _completedQsos;
        if (pending.QsoIndex >= current.Length)
        {
            _pendingQsoConfirmation = null;
            return;
        }

        Qso provisional = current[pending.QsoIndex];
        bool duplicate = provisional.IsDuplicate;
        QsoErrorEvaluation errors = DetermineLogErrors(
            pending.Evaluation,
            pending.Command,
            completedStation,
            duplicate);
        LogError exchangeError = errors.Overall;

        StationIdentity truth = completedStation.Identity;
        Qso confirmed = provisional with
        {
            TrueCall = truth.Callsign,
            TrueRst = ParseRst(truth.Rst),
            TrueNumber = truth.Number,
            TruePrecedence = truth.Precedence,
            TrueCheck = truth.Check,
            TrueSection = truth.Section,
            TrueExchange1 = truth.Exchange1,
            TrueExchange2 = truth.Exchange2,
            Points = exchangeError is LogError.None or LogError.Duplicate
                ? pending.Evaluation.Points
                : 0,
            AwaitingStationConfirmation = false,
            ExchangeError = exchangeError,
            Exchange1Error = errors.Exchange1,
            Exchange1SecondaryError = errors.Exchange1Secondary,
            Exchange2Error = errors.Exchange2,
            Exchange2SecondaryError = errors.Exchange2Secondary,
            ErrorText = errors.ErrorText,
            ColumnErrorFlags = CreateColumnErrorFlags(errors),
        };
        Qso[] next = (Qso[])current.Clone();
        next[pending.QsoIndex] = confirmed;
        Volatile.Write(ref _completedQsos, next);
        if (!duplicate && exchangeError == LogError.None)
        {
            RegisterVerifiedQso(pending.Evaluation);
        }

        RemoveReceiverSource(completedStation);
        _stations.Remove(completedStation);
        _pendingQsoConfirmation = null;
        _revision++;
        PublishEvent(
            SessionEventKind.QsoLogged,
            confirmed.Call + "|CONFIRMED|" + confirmed.ErrorText.Trim());
    }

    private void RegisterVerifiedQso(ContestQsoEvaluation evaluation)
    {
        _workedCalls.Add(evaluation.Call);
        _verifiedPoints += evaluation.Points;
        if (evaluation.UsesAdditiveScore)
        {
            _score = _verifiedPoints;
            return;
        }

        foreach (string multiplier in evaluation.Multiplier.Split(';'))
        {
            _verifiedMultipliers.Add(multiplier);
        }

        _score = _verifiedPoints * _verifiedMultipliers.Count;
    }

    private static uint CreateColumnErrorFlags(QsoErrorEvaluation errors)
    {
        uint flags = 0;
        if (errors.Overall == LogError.Call)
        {
            flags |= 1U;
        }

        if (errors.Exchange1 != LogError.None)
        {
            flags |= 1U << 1;
        }

        if (errors.Exchange1Secondary != LogError.None)
        {
            flags |= 1U << 2;
        }

        if (errors.Exchange2 != LogError.None)
        {
            flags |= 1U << 3;
        }

        if (errors.Exchange2Secondary != LogError.None)
        {
            flags |= 1U << 4;
        }

        if (errors.Overall is LogError.Nil)
        {
            flags |= 1U << 5;
        }

        return flags;
    }

    private QsoErrorEvaluation DetermineLogErrors(
        ContestQsoEvaluation evaluation,
        LogQsoCommand command,
        SimulatedStation? station,
        bool duplicate)
    {
        if (station is null)
        {
            return new(LogError.Nil, LogError.None, LogError.None, LogError.None,
                LogError.None, "NIL");
        }

        StationIdentity truth = station.Identity;
        var corrections = new List<string>();
        if (duplicate)
        {
            corrections.Add("DUP");
        }

        bool callMismatch = !evaluation.Call.Equals(
            truth.Callsign,
            StringComparison.Ordinal);
        if (callMismatch)
        {
            corrections.Add(truth.Callsign);
        }

        LogError exchange1 = LogError.None;
        LogError exchange1Secondary = LogError.None;
        LogError exchange2 = LogError.None;
        LogError exchange2Secondary = LogError.None;
        bool usesRst = ContestRulesCatalog.Get(_settings.ContestId)
            .BaselineReceivedExchangeTypes.First == ExchangeType1.Rst;
        if (usesRst && evaluation.Rst != ParseRst(truth.Rst))
        {
            exchange1 = LogError.Rst;
            corrections.Add(truth.Rst);
        }

        switch (_settings.ContestId.Value)
        {
            case "scWpx" or "scHst":
                if (evaluation.Number != truth.Number)
                {
                    exchange2 = LogError.Number;
                    corrections.Add(truth.Number.ToString(CultureInfo.InvariantCulture));
                }

                break;
            case "scCwt":
                if (!TextEquivalent(command.Exchange1, truth.Exchange1))
                {
                    exchange1 = LogError.Name;
                    corrections.Add(truth.Exchange1);
                }

                if (!TextEquivalent(command.Exchange2, truth.Exchange2))
                {
                    exchange2 = IsNumericText(truth.Exchange2)
                        ? LogError.Number
                        : LogError.Qth;
                    corrections.Add(truth.Exchange2);
                }

                break;
            case "scSst":
                if (!TextEquivalent(command.Exchange1, truth.Exchange1))
                {
                    exchange1 = LogError.Name;
                    corrections.Add(truth.Exchange1);
                }

                if (!TextEquivalent(command.Exchange2, truth.Exchange2))
                {
                    exchange2 = LogError.Qth;
                    corrections.Add(truth.Exchange2);
                }

                break;
            case "scFieldDay":
                if (!TextEquivalent(command.Exchange1, truth.Exchange1))
                {
                    exchange1 = LogError.Class;
                    corrections.Add(truth.Exchange1);
                }

                if (!TextEquivalent(command.Exchange2, truth.Exchange2))
                {
                    exchange2 = LogError.Section;
                    corrections.Add(truth.Exchange2);
                }

                break;
            case "scCQWW":
                if (!CutNumberEquivalent(command.Exchange2, truth.Exchange2))
                {
                    exchange2 = LogError.Zone;
                    corrections.Add(truth.Exchange2);
                }

                break;
            case "scArrlDx":
                bool receivingPower = StationReferenceCatalog
                    .IsArrlDxHomeCallLocal(_settings.StationCall);
                bool arrlDxExchangeMatches = receivingPower
                    ? PowerEquivalent(command.Exchange2, truth.Exchange2)
                    : TextEquivalent(command.Exchange2, truth.Exchange2);
                if (!arrlDxExchangeMatches)
                {
                    exchange2 = receivingPower
                        ? LogError.Power
                        : LogError.State;
                    corrections.Add(truth.Exchange2);
                }

                break;
            case "scNaQp":
                if (!TextEquivalent(command.Exchange1, truth.Exchange1))
                {
                    exchange1 = LogError.Name;
                    corrections.Add(truth.Exchange1);
                }

                bool naqpExchangeMatches = TextEquivalent(
                    command.Exchange2,
                    truth.Exchange2)
                    || (truth.Exchange2.Length == 0
                        && TextEquivalent(command.Exchange2, "DX"));
                if (!naqpExchangeMatches)
                {
                    exchange2 = LogError.State;
                    corrections.Add(truth.Exchange2);
                }

                break;
            case "scAllJa" or "scAcag":
                if (!TextEquivalent(command.Exchange2, truth.Exchange2))
                {
                    exchange2 = LogError.Number;
                    corrections.Add(truth.Exchange2);
                }

                break;
            case "scIaruHf":
                if (!TextEquivalent(command.Exchange2, truth.Exchange2))
                {
                    exchange2 = IsNumericText(truth.Exchange2)
                        ? LogError.Zone
                        : LogError.Society;
                    corrections.Add(truth.Exchange2);
                }

                break;
            case "scArrlSS":
                if (evaluation.Number != truth.Number)
                {
                    exchange1 = LogError.Number;
                    corrections.Add(truth.Number.ToString(CultureInfo.InvariantCulture));
                }

                if (!TextEquivalent(evaluation.Precedence, truth.Precedence))
                {
                    exchange1Secondary = LogError.Precedence;
                    corrections.Add(truth.Precedence);
                }

                if (evaluation.Check != truth.Check)
                {
                    exchange2 = LogError.Check;
                    corrections.Add(truth.Check.ToString("D2", CultureInfo.InvariantCulture));
                }

                if (!TextEquivalent(evaluation.Section, truth.Section))
                {
                    exchange2Secondary = LogError.Section;
                    corrections.Add(truth.Section);
                }

                break;
        }

        LogError overall = callMismatch
            ? LogError.Call
            : exchange1 != LogError.None
                ? exchange1
                : exchange1Secondary != LogError.None
                    ? exchange1Secondary
                    : exchange2 != LogError.None
                        ? exchange2
                        : exchange2Secondary != LogError.None
                            ? exchange2Secondary
                            : duplicate
                                ? LogError.Duplicate
                                : LogError.None;
        return new(
            overall,
            exchange1,
            exchange1Secondary,
            exchange2,
            exchange2Secondary,
            corrections.Count == 0 ? "   " : string.Join(' ', corrections));
    }

    private static bool TextEquivalent(string left, string right) =>
        left.Trim().Equals(
            right.Trim(),
            StringComparison.OrdinalIgnoreCase);

    private static bool IsNumericText(string value) => value.Length > 0
        && value.All(Char.IsAsciiDigit);

    private static bool CutNumberEquivalent(string left, string right)
    {
        return TryParseCutNumber(left, out int parsedLeft)
            && TryParseCutNumber(right, out int parsedRight)
            && parsedLeft == parsedRight;
    }

    private static bool PowerEquivalent(string left, string right) =>
        NormalizePower(left).Equals(
            NormalizePower(right),
            StringComparison.Ordinal);

    private static bool TryParseCutNumber(string value, out int number)
    {
        return int.TryParse(
            NormalizePower(value),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out number);
    }

    private static string NormalizePower(string value) => value
        .Trim()
        .ToUpperInvariant()
        .Replace('T', '0')
        .Replace('O', '0')
        .Replace('A', '1')
        .Replace('N', '9');

    private static int ParseRst(string? value)
    {
        return CqWpxContestRules.ParseRst(value ?? string.Empty);
    }

    private CommandResult ApplyControlExpired(
        ExpireControlLeaseCommand command)
    {
        if (_state == SessionState.Running)
        {
            _state = SessionState.Paused;
        }

        _revision++;
        PublishEvent(SessionEventKind.ControlExpired, command.ClientId.Value);
        return AcceptedResult();
    }

    private static string JoinMessage(params string[] parts) =>
        string.Join(
            ' ',
            parts.Where(part => !string.IsNullOrWhiteSpace(part)));

    private void ApplyClose(TaskCompletionSource<bool> completion)
    {
        StopAutomaticTimer();
        _state = SessionState.Closed;
        _revision++;
        PublishEvent(SessionEventKind.Closed, null);
        PublishSnapshot();
        completion.TrySetResult(true);
    }

    private void StartAutomaticTimer()
    {
        if (!_automaticTiming)
        {
            return;
        }

        StopAutomaticTimer();
        _automaticTimer = new PeriodicTimer(_blockPeriod);
        _automaticBlockClock.Start(_simulationBlock);
    }

    private void StopAutomaticTimer()
    {
        _automaticTimer?.Dispose();
        _automaticTimer = null;
    }

    private void ClearLiveStationState()
    {
        _stations.Clear();
        _receiverSources.Clear();
        _lastCaller = null;
        _pendingOperatorReception = null;
        _pendingQsoConfirmation = null;
        _esmSentCall = null;
        _esmExchangeSent = false;
        _operatorMessageHasCq = false;
        _operatorMessageHasThankYou = false;
        _operatorMessageHasMyCall = false;
        _continuousActivity = false;
    }

    private void Reject(
        RequestRecord request,
        string errorCode,
        string message)
    {
        PublishEvent(SessionEventKind.CommandRejected, errorCode);
        request.Completion.TrySetResult(RejectedResult(errorCode, message));
    }

    private CommandResult InvalidState(string action)
    {
        return RejectedResult(
            DomainErrorCodes.InvalidSessionState,
            $"Cannot {action} while the session is {_state}.");
    }

    private CommandResult AcceptedResult(
        EnterSendMessageResult? enterSendMessage = null)
    {
        return new(
            Accepted: true,
            ErrorCode: null,
            Message: null,
            AppliedRevision: _revision,
            AppliedBlock: _simulationBlock,
            enterSendMessage);
    }

    private CommandResult RejectedResult(
        string errorCode,
        string message,
        EnterSendMessageResult? enterSendMessage = null)
    {
        return new(
            Accepted: false,
            errorCode,
            message,
            _revision,
            _simulationBlock,
            enterSendMessage);
    }

    private void PublishEvent(SessionEventKind kind, string? detail)
    {
        SessionEvent sessionEvent = new(
            _engineEpoch,
            _sessionId,
            ++_eventSequence,
            _revision,
            _simulationBlock,
            kind,
            detail);
        lock (_subscriberGate)
        {
            _eventHistory.Enqueue(sessionEvent);
            while (_eventHistory.Count > EventHistoryCapacity)
            {
                _eventHistory.Dequeue();
            }
        }

        Publish(SessionUpdate.FromEvent(sessionEvent));
    }

    private void PublishSnapshot()
    {
        SessionSnapshot snapshot = CreateSnapshot();
        Volatile.Write(ref _snapshot, snapshot);
        Publish(SessionUpdate.FromSnapshot(snapshot));
    }

    private void Publish(SessionUpdate update)
    {
        lock (_subscriberGate)
        {
            for (int index = _subscribers.Count - 1; index >= 0; index--)
            {
                Subscriber subscriber = _subscribers[index];
                if (!subscriber.Channel.Writer.TryWrite(update))
                {
                    subscriber.MarkResyncRequired();
                    subscriber.Channel.Writer.TryComplete();
                    _subscribers.RemoveAt(index);
                }
            }
        }
    }

    private SessionUpdate CreateResyncUpdate() =>
        SessionUpdate.FromEvent(
            new(
                _engineEpoch,
                _sessionId,
                _eventSequence,
                _revision,
                _simulationBlock,
                SessionEventKind.ResyncRequired,
                DomainErrorCodes.ResyncRequired));

    private SessionSnapshot CreateSnapshot(string? error = null)
    {
        AudioSinkMetrics metrics = _audioSink is IAudioSinkMetricsSource source
            ? source.GetMetrics()
            : new(
                QueuedBlocks: 0,
                UnderrunCount: 0,
                DroppedBlockCount: 0,
                IsHealthy: true);
        bool audioIsActive = _state is SessionState.Running or SessionState.Paused;
        TimeSpan elapsed = TimeSpan.FromSeconds(
            (double)_renderedSamples / SimulationAudioProfile.SampleRate);
        ActiveStationSnapshot[] activeStations = _stations
            .Select(station => station.CreateSnapshot())
            .ToArray();
        OperatorState? activeOperatorState = _stations
            .LastOrDefault(
                station => station.Identity.Callsign.Equals(
                    _lastCaller,
                    StringComparison.Ordinal))
            ?.Operator.State
            ?? _stations.LastOrDefault()?.Operator.State;
        return new(
            _engineEpoch,
            _sessionId,
            _state,
            _revision,
            _simulationBlock,
            _renderedSamples,
            elapsed,
            _settings.Seed,
            _settings.ContestId,
            _settings.RunModeId,
            _lastCaller,
            _qsoCount,
            _score,
            error,
            audioIsActive ? metrics.QueuedBlocks : 0,
            audioIsActive ? metrics.UnderrunCount : 0,
            audioIsActive ? metrics.DroppedBlockCount : 0,
            !audioIsActive || metrics.IsHealthy,
            _lastOperatorMessage,
            _currentWordsPerMinute,
            _currentBandwidthHz,
            _ritOffsetHz,
            _lastLoggedCall,
            activeOperatorState,
            QsoRateCalculator.Calculate(_completedQsos, elapsed),
            activeStations,
            _qsbEnabled,
            _currentMonitorLevelDb,
            _qskEnabled,
            _continuousActivity);
    }

    private void FailPendingCommands(Exception exception)
    {
        lock (_requests)
        {
            foreach (RequestRecord request in _requests.Values)
            {
                request.Completion.TrySetException(exception);
            }
        }
    }

    private void CompleteSubscribers()
    {
        lock (_subscriberGate)
        {
            foreach (Subscriber subscriber in _subscribers)
            {
                subscriber.Channel.Writer.TryComplete();
            }

            _subscribers.Clear();
        }
    }

    private readonly record struct ReceiverSource(
        SimulatedStation? Caller,
        QrnBurstStation? QrnBurst,
        QrmStation? QrmStation)
    {
        public static ReceiverSource FromCaller(
            SimulatedStation caller) =>
            new(
                caller
                    ?? throw new ArgumentNullException(nameof(caller)),
                null,
                null);

        public static ReceiverSource FromQrnBurst(
            QrnBurstStation burst) =>
            new(
                null,
                burst
                    ?? throw new ArgumentNullException(nameof(burst)),
                null);

        public static ReceiverSource FromQrmStation(
            QrmStation station) =>
            new(
                null,
                null,
                station
                    ?? throw new ArgumentNullException(nameof(station)));
    }

    private abstract record WorkItem;

    private sealed record CommandWorkItem(RequestRecord Record) : WorkItem;

    private sealed record CloseWorkItem(
        TaskCompletionSource<bool> Completion) : WorkItem;

    private sealed record PendingOperatorReception(
        StationMessage Message,
        string CopiedCall);

    private sealed record QsoErrorEvaluation(
        LogError Overall,
        LogError Exchange1,
        LogError Exchange1Secondary,
        LogError Exchange2,
        LogError Exchange2Secondary,
        string ErrorText);

    private sealed record PendingQsoConfirmation(
        int QsoIndex,
        LogQsoCommand Command,
        ContestQsoEvaluation Evaluation);

    private sealed record CompletedStationMatch(
        SimulatedStation Station,
        int Index,
        CallMatch Match,
        int CallConfidence);

    private sealed record RequestRecord(
        SessionCommand Command,
        TaskCompletionSource<CommandResult> Completion);

    private sealed class Subscriber(Channel<SessionUpdate> channel)
    {
        private int _resyncRequired;

        public Channel<SessionUpdate> Channel { get; } = channel;

        public bool ResyncRequired =>
            Volatile.Read(ref _resyncRequired) != 0;

        public void MarkResyncRequired()
        {
            Interlocked.Exchange(ref _resyncRequired, 1);
        }
    }
}
