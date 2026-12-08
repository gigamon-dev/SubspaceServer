using Microsoft.Extensions.ObjectPool;
using SS.Core;
using SS.Core.ComponentAdvisors;
using SS.Core.ComponentCallbacks;
using SS.Core.ComponentInterfaces;
using SS.Core.Map;
using SS.Packets.Game;
using SS.Replay.FileFormat;
using SS.Replay.FileFormat.Events;
using SS.Utilities;
using SS.Utilities.Binary;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using ReplaySettings = SS.Replay.ConfigHelp.ReplaySettings.Replay;

namespace SS.Replay
{
    /// <summary>
    /// A module that provides functionality to record and playback in-game replays.
    /// </summary>
    /// <remarks>
    /// This is based on the ASSS 'record' module.
    /// It uses the same file format (with additions), and intends to stay compatible with replays recorded by ASSS.
    /// 
    /// The implementation of this differs from ASSS in that it:
    /// - Does all file operations (including opening of streams) on a worker thread.
    /// - The playback thread queues up mainloop workitems.
    /// 
    /// This implementation adds the following functionality which is not included in ASSS:
    /// - balls (based on the PowerBall Zone fork of the 'record' module)
    /// - bricks (based on the PowerBall Zone fork of the 'record' module)
    /// - flags (both static flags and carriable flags)
    /// - crowns
    /// - door & green seeds (door timings will be in sync, greens will gradually become in sync)
    /// - attach, detach, turret kickoff
    ///
    /// Chat message functionality is also enhanced beyond that of ASSS.
    /// This module provides the ability to record and playback: public chat, public macro chat, spectator chat, team chat, and arena chat.
    /// There are config settings to toggle the recording and playback of each.
    /// 
    /// TODO:
    /// - Record existing bricks when a recording starts.
    ///   Add an event type to record multiple bricks (to correspond to a brick packet containing multiple bricks, rather than just one).
    ///   Unfortunately, there is no built-in way to clear bricks on a client. A hacky workaround would be to override client settings and
    ///   set Brick:BrickTime=0, send the client settings packet, unoverride, and send the client settings packet again.
    ///   Also needed, would be to enhance the bricks module to allow faking a brick so that the brick time can be set.
    /// - At the start of a replay, record the client settings packet. That way the client settings packet can be overriden on playback.
    /// - Add a command arg to <code>?replay play</code> to skip the map check (to override the arena's PlaybackMapCheckEnabled setting)
    /// - Add the ability to record multiple recordings in an arena at the same time.
    ///   Include the abiltity to record short clips, with overlapping windows, temporarily to memory (RecyclableMemoryStream) for highlights and
    ///   save them to disk when a highlight (goal scored, shot on goal, kill, use item) moment occurs.
    /// </remarks>
    [ModuleInfo($"""
        This module is based on the ASSS funky:record module. It also aims to be 
        compatible with playing replays recorded with the PowerBall Zone replay module.
        On top of all that, it goes further and attempts to cover recording and 
        playback of all aspects of the game including: flag games, crowns, 
        synchronization of doors & greens, etc.
        """)]
    public sealed class ReplayModule : IAsyncModule, IReplayController, IFreqManagerEnforcerAdvisor
    {
        private const uint MapChecksumKey = 0x46692018;
        private const int MaxRecordBuffer = 4096;
        private const string ReplayCommandName = "replay";

        /// <summary>
        /// How many replays <c>?replay list</c> shows when a count isn't given.
        /// </summary>
        private const int DefaultReplayListCount = 25;

        /// <summary>
        /// How long unloading waits for the recordings it stopped to finish writing their replay files.
        /// </summary>
        private static readonly TimeSpan RecordingEndTimeout = TimeSpan.FromSeconds(10);

        private readonly IArenaManager _arenaManager;
        private readonly IBalls _balls;
        private readonly IBrickManager _brickManager;
        private readonly IChat _chat;
        private readonly IClientSettings _clientSettings;
        private readonly ICommandManager _commandManager;
        private readonly IConfigManager _configManager;
        private readonly ICrowns _crowns;
        private readonly IFake _fake;
        private readonly IGame _game;
        private readonly ILagCollect _lagCollect;
        private readonly ILagQuery _lagQuery;
        private readonly ILogManager _logManager;
        private readonly IMainloop _mainloop;
        private readonly IMapData _mapData;
        private readonly INetwork _network;
        private readonly IObjectPoolManager _objectPoolManager;
        private readonly IPlayerData _playerData;
        private readonly ISecuritySeedSync _securitySeedSync;

        private InterfaceRegistrationToken<IReplayController>? _iReplayControllerToken;

        private ArenaDataKey<ArenaData> _adKey;

        private static readonly ArrayPool<byte> _recordBufferPool = ArrayPool<byte>.Create();

        /// <summary>
        /// The recorder tasks that haven't been cleaned up yet, including ones whose arena was destroyed, so that unloading can wait for them.
        /// </summary>
        private readonly HashSet<Task> _recorderTasks = [];
        private readonly Lock _recorderTasksLock = new();

        private readonly Action<(Player Player, uint C2SLatency)> _mainloopWorkItem_C2SLatencyEstimateChanged;
        private readonly Action<(Arena Arena, Task Task, BlockingCollection<RecordBuffer> Queue)> _mainloopWorkItem_EndRecording;

        public ReplayModule(
            IArenaManager arenaManager,
            IBalls balls,
            IBrickManager brickManager,
            IChat chat,
            IClientSettings clientSettings,
            ICommandManager commandManager,
            IConfigManager configManager,
            ICrowns crowns,
            IFake fake,
            IGame game,
            ILagCollect lagCollect,
            ILagQuery lagQuery,
            ILogManager logManager,
            IMainloop mainloop,
            IMapData mapData,
            INetwork network,
            IObjectPoolManager objectPoolManager,
            IPlayerData playerData,
            ISecuritySeedSync securitySeedSync)
        {
            _arenaManager = arenaManager ?? throw new ArgumentNullException(nameof(arenaManager));
            _balls = balls ?? throw new ArgumentNullException(nameof(balls));
            _brickManager = brickManager ?? throw new ArgumentNullException(nameof(brickManager));
            _chat = chat ?? throw new ArgumentNullException(nameof(chat));
            _clientSettings = clientSettings ?? throw new ArgumentNullException(nameof(clientSettings));
            _commandManager = commandManager ?? throw new ArgumentNullException(nameof(commandManager));
            _configManager = configManager ?? throw new ArgumentNullException(nameof(configManager));
            _crowns = crowns ?? throw new ArgumentNullException(nameof(crowns));
            _fake = fake ?? throw new ArgumentNullException(nameof(fake));
            _game = game ?? throw new ArgumentNullException(nameof(game));
            _lagCollect = lagCollect ?? throw new ArgumentNullException(nameof(lagCollect));
            _lagQuery = lagQuery ?? throw new ArgumentNullException(nameof(lagQuery));
            _logManager = logManager ?? throw new ArgumentNullException(nameof(logManager));
            _mainloop = mainloop ?? throw new ArgumentNullException(nameof(mainloop));
            _mapData = mapData ?? throw new ArgumentNullException(nameof(mapData));
            _network = network ?? throw new ArgumentNullException(nameof(network));
            _objectPoolManager = objectPoolManager ?? throw new ArgumentNullException(nameof(objectPoolManager));
            _playerData = playerData ?? throw new ArgumentNullException(nameof(playerData));
            _securitySeedSync = securitySeedSync ?? throw new ArgumentNullException(nameof(securitySeedSync));

            _mainloopWorkItem_C2SLatencyEstimateChanged = MainloopWorkItem_C2SLatencyEstimateChanged;
            _mainloopWorkItem_EndRecording = MainloopWorkItem_EndRecording;
        }

        #region Module members

        Task<bool> IAsyncModule.LoadAsync(IComponentBroker broker, CancellationToken cancellationToken)
        {
            _adKey = _arenaManager.AllocateArenaData<ArenaData>();

            _commandManager.AddCommand(ReplayCommandName, Command_replay);
            _commandManager.AddCommand("gamerecord", Command_replay);
            _commandManager.AddCommand("rec", Command_replay);

            _network.AddPacket(C2SPacketType.Position, Packet_Position);

            ArenaActionCallback.Register(broker, Callback_ArenaAction);
            SecuritySeedChangedCallback.Register(broker, Callback_SecuritySeedChanged);

            _iReplayControllerToken = broker.RegisterInterface<IReplayController>(this);
            return Task.FromResult(true);
        }

        async Task<bool> IAsyncModule.UnloadAsync(IComponentBroker broker, CancellationToken cancellationToken)
        {
            if (broker.UnregisterInterface(ref _iReplayControllerToken) != 0)
                return false;

            // Remove the commands first, so that nothing can start another recording.
            _commandManager.RemoveCommand(ReplayCommandName, Command_replay);
            _commandManager.RemoveCommand("gamerecord", Command_replay);
            _commandManager.RemoveCommand("rec", Command_replay);

            await EndRecordingsAsync();

            ArenaActionCallback.Unregister(broker, Callback_ArenaAction);
            SecuritySeedChangedCallback.Unregister(broker, Callback_SecuritySeedChanged);

            _network.RemovePacket(C2SPacketType.Position, Packet_Position);

            _arenaManager.FreeArenaData(ref _adKey);

            return true;
        }

        /// <summary>
        /// Stops the recordings in progress and waits for them to finish writing their replay files, so that the files are complete.
        /// </summary>
        private async Task EndRecordingsAsync()
        {
            lock (_recorderTasksLock)
            {
                if (_recorderTasks.Count == 0)
                    return;
            }

            // Stop them on the mainloop thread, since it's the one that adds events to them.
            if (_mainloop.IsMainloop)
            {
                StopAllRecordings();
            }
            else
            {
                TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

                bool queued = _mainloop.QueueMainWorkItem(
                    static state =>
                    {
                        try
                        {
                            state.Module.StopAllRecordings();
                            state.Stopped.SetResult();
                        }
                        catch (Exception ex)
                        {
                            state.Stopped.SetException(ex);
                        }
                    },
                    (Module: this, Stopped: stopped));

                if (queued)
                {
                    await stopped.Task;
                }
                else
                {
                    // The mainloop isn't running anymore, so nothing is adding events to them.
                    StopAllRecordings();
                }
            }

            Task[] recorderTasks;

            lock (_recorderTasksLock)
            {
                recorderTasks = [.. _recorderTasks];
            }

            try
            {
                await Task.WhenAll(recorderTasks).WaitAsync(RecordingEndTimeout);
            }
            catch (TimeoutException)
            {
                _logManager.LogM(LogLevel.Warn, nameof(ReplayModule), $"Recordings didn't finish writing their replay files within {RecordingEndTimeout.TotalSeconds} seconds.");
            }
            catch (Exception ex)
            {
                // A recorder task failed (e.g., an I/O error when closing the file). It's done, so don't let it stop the unload.
                _logManager.LogM(LogLevel.Warn, nameof(ReplayModule), $"Error ending a recording. {ex}");
            }
        }

        private void StopAllRecordings()
        {
            _arenaManager.Lock();

            try
            {
                foreach (Arena arena in _arenaManager.Arenas)
                {
                    StopRecording(arena);
                }
            }
            finally
            {
                _arenaManager.Unlock();
            }
        }

        #endregion

        #region IReplay

        ReplayState IReplayController.GetState(Arena arena)
        {
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return ReplayState.None;

            return ad.State;
        }

        bool IReplayController.StartRecording(Arena arena, string filePath, string? comments)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return false;

            return StartRecording(arena, filePath, null, comments);
        }

        bool IReplayController.StopRecording(Arena arena)
        {
            return StopRecording(arena);
        }

        bool IReplayController.StartPlayback(Arena arena, string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return false;

            return StartPlayback(arena, filePath, null);
        }

        bool IReplayController.PausePlayback(Arena arena)
        {
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return false;

            lock (ad.Lock)
            {
                if (ad.State == ReplayState.Playing && !ad.IsPlaybackPaused)
                {
                    ad.PlaybackQueue.Add(PlaybackCommand.Pause);
                    return true;
                }
            }

            return false;
        }

        bool IReplayController.ResumePlayback(Arena arena)
        {
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return false;

            lock (ad.Lock)
            {
                if (ad.State == ReplayState.Playing && ad.IsPlaybackPaused)
                {
                    ad.PlaybackQueue.Add(PlaybackCommand.Resume);
                    return true;
                }
            }

            return false;
        }

        bool IReplayController.StopPlayback(Arena arena)
        {
            return StopPlayback(arena);
        }

        #endregion

        #region IFreqManagerEnforcerAdvisor

        ShipMask IFreqManagerEnforcerAdvisor.GetAllowableShips(Player player, ShipType ship, short freq, StringBuilder? errorMessage)
        {
            errorMessage?.Append("Ships are disabled for playback.");
            return ShipMask.None;
        }

        bool IFreqManagerEnforcerAdvisor.CanChangeToFreq(Player player, short newFreq, StringBuilder? errorMessage)
        {
            Arena? arena = player.Arena;
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return false;

            if (ad.Settings.PlaybackLockTeams)
            {
                errorMessage?.Append("Teams are locked for playback.");
                return false;
            }
            else
            {
                return true;
            }
        }

        #endregion

        #region Callbacks

        private void Callback_ArenaAction(Arena arena, ArenaAction action)
        {
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            if (action == ArenaAction.Create)
            {
                ad.Settings = new(_configManager, arena.Cfg!);

                ad.State = ReplayState.None;
            }
            else if (action == ArenaAction.Destroy)
            {
                if (ad.State == ReplayState.Recording)
                    StopRecording(arena);
                else if (ad.State == ReplayState.Playing)
                    StopPlayback(arena);
            }
        }

        private void Callback_PlayerAction(Player player, PlayerAction action, Arena? arena)
        {
            Debug.Assert(_mainloop.IsMainloop);

            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            if (action == PlayerAction.EnterArena)
            {
                byte[] buffer = _recordBufferPool.Rent(Enter.Length);
                ref Enter enter = ref MemoryMarshal.AsRef<Enter>(buffer.AsSpan(0, Enter.Length));
                enter = new(ServerTick.Now, (short)player.Id, player.Name, player.Squad, player.Ship, player.Freq);

                ad.RecorderQueue!.Add(new RecordBuffer(buffer, Enter.Length));
            }
            else if (action == PlayerAction.LeaveArena)
            {
                byte[] buffer = _recordBufferPool.Rent(Leave.Length);
                ref Leave leave = ref MemoryMarshal.AsRef<Leave>(buffer.AsSpan(0, Leave.Length));
                leave = new(ServerTick.Now, (short)player.Id);

                ad.RecorderQueue!.Add(new RecordBuffer(buffer, Leave.Length));
            }
        }

        private void Callback_ShipFreqChange(Player player, ShipType newShip, ShipType oldShip, short newFreq, short oldFreq)
        {
            Debug.Assert(_mainloop.IsMainloop);

            Arena? arena = player.Arena;
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            if (newShip == oldShip)
            {
                byte[] buffer = _recordBufferPool.Rent(FreqChange.Length);
                ref FreqChange freqChange = ref MemoryMarshal.AsRef<FreqChange>(buffer.AsSpan(0, FreqChange.Length));
                freqChange = new(ServerTick.Now, (short)player.Id, newFreq);

                ad.RecorderQueue!.Add(new RecordBuffer(buffer, FreqChange.Length));
            }
            else
            {
                byte[] buffer = _recordBufferPool.Rent(ShipChange.Length);
                ref ShipChange shipChange = ref MemoryMarshal.AsRef<ShipChange>(buffer.AsSpan(0, ShipChange.Length));
                shipChange = new(ServerTick.Now, (short)player.Id, newShip, newFreq);

                ad.RecorderQueue!.Add(new RecordBuffer(buffer, ShipChange.Length));

                if (oldShip == ShipType.Spec && newShip != ShipType.Spec // changing from spec into a ship
                    && _lagQuery.TryGetC2SMinLatencyEstimate(player, out uint c2sLatency))
                {
                    RecordC2SLatencyEstimate(ad, player, c2sLatency);
                }
            }
        }

        private void Callback_Kill(Arena arena, Player killer, Player killed, short bounty, short flagCount, short points, Prize green)
        {
            Debug.Assert(_mainloop.IsMainloop);

            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            byte[] buffer = _recordBufferPool.Rent(Kill.Length);
            ref Kill kill = ref MemoryMarshal.AsRef<Kill>(buffer.AsSpan(0, Kill.Length));
            kill = new(ServerTick.Now, (short)killer.Id, (short)killed.Id, points, flagCount);

            ad.RecorderQueue!.Add(new RecordBuffer(buffer, Kill.Length));
        }

        private void Callback_ChatMessage(Arena? arena, Player? player, ChatMessageType type, ChatSound sound, Player? toPlayer, short freq, ReadOnlySpan<char> message)
        {
            Debug.Assert(_mainloop.IsMainloop);

            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            if ((type == ChatMessageType.Arena && ad.Settings.RecordArenaChat)
                || (type == ChatMessageType.Pub && ad.Settings.RecordPublicChat)
                || (type == ChatMessageType.PubMacro && ad.Settings.RecordPublicMacroChat)
                || (type == ChatMessageType.Freq && (freq == arena.SpecFreq ? ad.Settings.RecordSpecChat : ad.Settings.RecordTeamChat)))
            {
                int messageByteCount = StringUtils.DefaultEncoding.GetByteCount(message) + 1;
                byte[] buffer = _recordBufferPool.Rent(Chat.Length + messageByteCount);
                ref Chat chat = ref MemoryMarshal.AsRef<Chat>(buffer.AsSpan(0, Chat.Length));
                short fromPlayerId = (short)(player is not null ? player.Id : -1);
                chat = new(ServerTick.Now, fromPlayerId, type, sound, (ushort)messageByteCount);
                Span<byte> messageBytes = buffer.AsSpan(Chat.Length, messageByteCount);
                messageBytes.WriteNullTerminatedString(message);

                ad.RecorderQueue!.Add(new RecordBuffer(buffer, Chat.Length + messageByteCount));
            }
        }

        private void Callback_BricksPlaced(Arena arena, Player? player, IReadOnlyList<BrickData> bricks)
        {
            Debug.Assert(_mainloop.IsMainloop);

            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            // TODO: Add another type of brick event that supports multiple bricks
            for (int i = 0; i < bricks.Count; i++) // use indexing, not enumerator (to avoid the boxing allocation)
            {
                BrickData brickData = bricks[i];

                byte[] buffer = _recordBufferPool.Rent(Brick.Length);
                ref Brick brick = ref MemoryMarshal.AsRef<Brick>(buffer.AsSpan(0, Brick.Length));
                brick = new(ServerTick.Now, in brickData);

                ad.RecorderQueue!.Add(new(buffer, Brick.Length));
            }
        }

        private void Callback_BallPacketSent(Arena arena, ref readonly BallPacket ballPacket)
        {
            Debug.Assert(_mainloop.IsMainloop);

            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            byte[] buffer = _recordBufferPool.Rent(BallPacketWrapper.Length);
            ref BallPacketWrapper ballPacketWrapper = ref MemoryMarshal.AsRef<BallPacketWrapper>(buffer.AsSpan(0, BallPacketWrapper.Length));
            ballPacketWrapper = new(ServerTick.Now, in ballPacket);

            ad.RecorderQueue!.Add(new(buffer, BallPacketWrapper.Length));
        }

        private void Callback_CrownToggled(Player player, bool on)
        {
            Debug.Assert(_mainloop.IsMainloop);

            Arena? arena = player.Arena;
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            byte[] buffer = _recordBufferPool.Rent(CrownToggle.Length);
            ref CrownToggle crownToggle = ref MemoryMarshal.AsRef<CrownToggle>(buffer.AsSpan(0, CrownToggle.Length));
            crownToggle = new(ServerTick.Now, on, (short)player.Id);

            ad.RecorderQueue!.Add(new RecordBuffer(buffer, CrownToggle.Length));
        }

        private void Callback_SecuritySeedChanged(uint greenSeed, uint doorSeed, ServerTick timestamp)
        {
            Debug.Assert(_mainloop.IsMainloop);

            _arenaManager.Lock();

            try
            {
                foreach (Arena arena in _arenaManager.Arenas)
                {
                    if (!arena.TryGetExtraData(_adKey, out ArenaData? ad))
                        continue;

                    if (ad.State == ReplayState.Recording && ad.RecorderQueue is not null && !ad.RecorderQueue.IsAddingCompleted)
                    {
                        byte[] buffer = _recordBufferPool.Rent(SecuritySeedChange.Length);
                        ref SecuritySeedChange seedChange = ref MemoryMarshal.AsRef<SecuritySeedChange>(buffer.AsSpan(0, SecuritySeedChange.Length));
                        seedChange = new(timestamp, greenSeed, doorSeed, 0);

                        ad.RecorderQueue.Add(new RecordBuffer(buffer, SecuritySeedChange.Length));
                    }
                }
            }
            finally
            {
                _arenaManager.Unlock();
            }
        }

        private void Callback_FlagGameReset(Arena arena, short winnerFreq, int points)
        {
            Debug.Assert(_mainloop.IsMainloop);

            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            // static flags
            if (QueueStaticFlagFullUpdate(arena, ad))
                return;

            // carry flags
            ICarryFlagGame? carryFlagGame = arena.GetInterface<ICarryFlagGame>();
            if (carryFlagGame is not null)
            {
                arena.ReleaseInterface(ref carryFlagGame);

                byte[] buffer = _recordBufferPool.Rent(CarryFlagGameReset.Length);
                ref CarryFlagGameReset gameReset = ref MemoryMarshal.AsRef<CarryFlagGameReset>(buffer.AsSpan(0, CarryFlagGameReset.Length));
                gameReset = new(ServerTick.Now, winnerFreq, points);
                ad.RecorderQueue!.Add(new RecordBuffer(buffer, CarryFlagGameReset.Length));
                return;
            }

            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, "Flag game reset in the arena, but was unable record the event.");
        }

        private void Callback_StaticFlagClaimed(Arena arena, Player player, short flagId, short oldFreq, short newFreq)
        {
            Debug.Assert(_mainloop.IsMainloop);

            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            byte[] buffer = _recordBufferPool.Rent(StaticFlagClaimed.Length);
            ref StaticFlagClaimed claimed = ref MemoryMarshal.AsRef<StaticFlagClaimed>(buffer.AsSpan(0, StaticFlagClaimed.Length));
            claimed = new(ServerTick.Now, flagId, (short)player.Id);
            ad.RecorderQueue!.Add(new RecordBuffer(buffer, StaticFlagClaimed.Length));
        }

        private void Callback_CarryFlagOnMap(Arena arena, short flagId, TileCoordinates coordinates, short freq)
        {
            Debug.Assert(_mainloop.IsMainloop);

            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            QueueCarryFlagOnMap(ad, flagId, coordinates, freq);
        }

        private void Callback_CarryFlagPickup(Arena arena, Player player, short flagId, FlagPickupReason reason)
        {
            Debug.Assert(_mainloop.IsMainloop);

            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            QueueCarryFlagPickup(ad, flagId, player);
        }

        private void Callback_CarryFlagDrop(Arena arena, Player player, short flagId, FlagLostReason reason)
        {
            Debug.Assert(_mainloop.IsMainloop);

            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            byte[] buffer = _recordBufferPool.Rent(CarryFlagDrop.Length);
            ref CarryFlagDrop drop = ref MemoryMarshal.AsRef<CarryFlagDrop>(buffer.AsSpan(0, CarryFlagDrop.Length));
            drop = new(ServerTick.Now, (short)player.Id);
            ad.RecorderQueue!.Add(new RecordBuffer(buffer, CarryFlagDrop.Length));
        }

        private void Callback_Attach(Player player, Player? to)
        {
            Debug.Assert(_mainloop.IsMainloop);

            Arena? arena = player.Arena;
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            if (to is not null && to.Arena != arena)
                return;

            byte[] buffer = _recordBufferPool.Rent(AttachChange.Length);
            ref AttachChange attachChange = ref MemoryMarshal.AsRef<AttachChange>(buffer.AsSpan(0, AttachChange.Length));
            attachChange = new(ServerTick.Now, (short)player.Id, to is null ? (short)-1 : (short)to.Id);
            ad.RecorderQueue!.Add(new RecordBuffer(buffer, AttachChange.Length));
        }

        private void Callback_TurretKickoff(Player player)
        {
            Debug.Assert(_mainloop.IsMainloop);

            Arena? arena = player.Arena;
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            byte[] buffer = _recordBufferPool.Rent(TurretKickoff.Length);
            ref TurretKickoff turretKickoff = ref MemoryMarshal.AsRef<TurretKickoff>(buffer.AsSpan(0, TurretKickoff.Length));
            turretKickoff = new(ServerTick.Now, (short)player.Id);
            ad.RecorderQueue!.Add(new RecordBuffer(buffer, TurretKickoff.Length));
        }

        private void Callback_C2SLatencyEstimateChanged(Player player, uint c2sLatency)
        {
            if (!_mainloop.IsMainloop)
            {
                _mainloop.QueueMainWorkItem(_mainloopWorkItem_C2SLatencyEstimateChanged, (player, c2sLatency));
            }
            else
            {
                Arena? arena = player.Arena;
                if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                    return;

                // This may have been queued to the mainloop thread while recording, and the recording stopped since.
                if (ad.State != ReplayState.Recording || ad.RecorderQueue is null || ad.RecorderQueue.IsAddingCompleted)
                    return;

                RecordC2SLatencyEstimate(ad, player, c2sLatency);
            }
        }

        private static void RecordC2SLatencyEstimate(ArenaData ad, Player player, uint c2sLatency)
        {
            byte[] buffer = _recordBufferPool.Rent(C2SLatencyEstimateChange.Length);
            ref C2SLatencyEstimateChange latencyChange = ref MemoryMarshal.AsRef<C2SLatencyEstimateChange>(buffer.AsSpan(0, C2SLatencyEstimateChange.Length));
            latencyChange = new(ServerTick.Now, (short)player.Id, c2sLatency);
            ad.RecorderQueue!.Add(new RecordBuffer(buffer, C2SLatencyEstimateChange.Length));
        }

        private void MainloopWorkItem_C2SLatencyEstimateChanged((Player Player, uint C2SLatency) dto)
        {
            Debug.Assert(_mainloop.IsMainloop);

            Callback_C2SLatencyEstimateChanged(dto.Player, dto.C2SLatency);
        }

        #endregion

        private void Packet_Position(Player player, ReadOnlySpan<byte> data, NetReceiveFlags flags)
        {
            Debug.Assert(_mainloop.IsMainloop);

            int length = data.Length;
            if (length != C2S_PositionPacket.Length && length != C2S_PositionPacket.LengthWithExtra)
                return;

            Arena? arena = player.Arena;
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            lock (ad.Lock)
            {
                if (ad.State != ReplayState.Recording)
                    return;
            }

            if (ad.RecorderQueue is null || ad.RecorderQueue.IsAddingCompleted) // only the mainloop thread changes this, so it can't happen between here the Add method call since this is the mainloop
                return;

            ref readonly C2S_PositionPacket c2sPosition = ref MemoryMarshal.AsRef<C2S_PositionPacket>(data);

            if (length == C2S_PositionPacket.Length)
            {
                // Does not have extra position data.
                byte[] buffer = _recordBufferPool.Rent(PositionWrapper.Length);
                ref PositionWrapper position = ref MemoryMarshal.AsRef<PositionWrapper>(buffer.AsSpan(0, PositionWrapper.Length));
                position = new(ServerTick.Now, (short)player.Id, in c2sPosition);
                ad.RecorderQueue.Add(new RecordBuffer(buffer, PositionWrapper.Length));
            }
            else if (length == C2S_PositionPacket.LengthWithExtra)
            {
                // Has extra position data.
                ref readonly ExtraPositionData extra = ref MemoryMarshal.AsRef<ExtraPositionData>(data.Slice(C2S_PositionPacket.Length, ExtraPositionData.Length));

                byte[] buffer = _recordBufferPool.Rent(PositionWithExtraWrapper.Length);
                ref PositionWithExtraWrapper position = ref MemoryMarshal.AsRef<PositionWithExtraWrapper>(buffer.AsSpan(0, PositionWithExtraWrapper.Length));
                position = new(ServerTick.Now, (short)player.Id, in c2sPosition, in extra);
                ad.RecorderQueue.Add(new RecordBuffer(buffer, PositionWithExtraWrapper.Length));
            }
        }

        [CommandHelp(
            Targets = CommandTarget.None,
            Args = "status | record <file> | play <file> | pause | stop | settings | list [-all] [<count> | <start> <count>]",
            Description = """
                Controls a replay recording or playback.
                'list' shows the replays that can be played in the current arena (recorded in an arena with the same base name),
                newest first. With -all, it shows every replay, grouped by the arena it was recorded in.
                It shows 25 by default. <count> changes how many, and <start> is where to start from (1 is the first).
                """)]
        private void Command_replay(ReadOnlySpan<char> commandName, ReadOnlySpan<char> parameters, Player player, ITarget target)
        {
            Debug.Assert(_mainloop.IsMainloop);

            Arena? arena = player.Arena;
            if (arena is null)
                return;

            if (!arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            Span<Range> ranges = stackalloc Range[2];
            int numRanges = parameters.Split(ranges, ' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (numRanges == 0)
            {
                _chat.SendMessage(player, $"{ReplayCommandName}: A subcommand is required. For instructions, see: ?man {ReplayCommandName}");
                return;
            }

            ReadOnlySpan<char> subCommand = parameters[ranges[0]];
            ReadOnlySpan<char> remaining = numRanges == 2 ? parameters[ranges[1]] : [];
            
            if (subCommand.Equals("record", StringComparison.OrdinalIgnoreCase))
            {
                if (remaining.IsEmpty)
                {
                    _chat.SendMessage(player, $"{ReplayCommandName}: A filename is required to record to.");
                    return;
                }

                if (!StartRecording(arena, remaining.ToString(), player, null))
                {
                    _chat.SendMessage(player, $"{ReplayCommandName}: A recording cannot be started at this time.");
                }
            }
            else if (subCommand.Equals("play", StringComparison.OrdinalIgnoreCase))
            {
                if (remaining.IsEmpty)
                {
                    _chat.SendMessage(player, $"{ReplayCommandName}: A filename is required to play from.");
                    return;
                }

                if (!StartPlayback(arena, remaining.ToString(), player))
                {
                    _chat.SendMessage(player, $"{ReplayCommandName}: A playback cannot be started at this time.");
                }
            }
            else if (subCommand.Equals("stop", StringComparison.OrdinalIgnoreCase))
            {
                lock (ad.Lock)
                {
                    if (ad.State == ReplayState.Playing)
                        StopPlayback(arena);
                    else if (ad.State == ReplayState.Recording)
                        StopRecording(arena);
                }
            }
            else if (subCommand.Equals("pause", StringComparison.OrdinalIgnoreCase))
            {
                bool success = false;

                lock (ad.Lock)
                {
                    if (ad.State == ReplayState.Playing)
                    {
                        if (ad.IsPlaybackPaused)
                            ad.PlaybackQueue.Add(PlaybackCommand.Resume);
                        else
                            ad.PlaybackQueue.Add(PlaybackCommand.Pause);

                        success = true;
                    }
                }

                if (!success)
                {
                    _chat.SendMessage(player, $"{ReplayCommandName}: Nothing is being played.");
                }
            }
            else if (subCommand.Equals("settings", StringComparison.OrdinalIgnoreCase))
            {
                _chat.SendMessage(player, $"{ReplayCommandName}: NotifyPlayback = {ad.Settings.NotifyPlayback}");
                _chat.SendMessage(player, $"{ReplayCommandName}: NotifyPlaybackError = {ad.Settings.NotifyPlaybackError}");
                _chat.SendMessage(player, $"{ReplayCommandName}: NotifyRecording = {ad.Settings.NotifyRecording}");
                _chat.SendMessage(player, $"{ReplayCommandName}: NotifyRecordingError = {ad.Settings.NotifyRecordingError}");
                _chat.SendMessage(player, $"{ReplayCommandName}: PlaybackMapCheckEnabled = {ad.Settings.PlaybackMapCheckEnabled}");
                _chat.SendMessage(player, $"{ReplayCommandName}: PlaybackSpecFreqCheckEnabled = {ad.Settings.PlaybackSpecFreqCheckEnabled}");
                _chat.SendMessage(player, $"{ReplayCommandName}: PlaybackLockTeams = {ad.Settings.PlaybackLockTeams}");
                _chat.SendMessage(player, $"{ReplayCommandName}: PlaybackPrintComments = {ad.Settings.PlaybackPrintComments}");
                _chat.SendMessage(player, $"{ReplayCommandName}: PlaybackPublicChat = {ad.Settings.PlaybackPublicChat}");
                _chat.SendMessage(player, $"{ReplayCommandName}: PlaybackPublicMacroChat = {ad.Settings.PlaybackPublicMacroChat}");
                _chat.SendMessage(player, $"{ReplayCommandName}: PlaybackSpecChat = {ad.Settings.PlaybackSpecChat}");
                _chat.SendMessage(player, $"{ReplayCommandName}: PlaybackTeamChat = {ad.Settings.PlaybackTeamChat}");
                _chat.SendMessage(player, $"{ReplayCommandName}: PlaybackArenaChat = {ad.Settings.PlaybackArenaChat}");
                _chat.SendMessage(player, $"{ReplayCommandName}: RecordPublicChat = {ad.Settings.RecordPublicChat}");
                _chat.SendMessage(player, $"{ReplayCommandName}: RecordPublicMacroChat = {ad.Settings.RecordPublicMacroChat}");
                _chat.SendMessage(player, $"{ReplayCommandName}: RecordSpecChat = {ad.Settings.RecordSpecChat}");
                _chat.SendMessage(player, $"{ReplayCommandName}: RecordTeamChat = {ad.Settings.RecordTeamChat}");
                _chat.SendMessage(player, $"{ReplayCommandName}: RecordArenaChat = {ad.Settings.RecordArenaChat}");
            }
            else if (subCommand.Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseListArguments(remaining, out bool all, out int start, out int count))
                {
                    _chat.SendMessage(player, $"{ReplayCommandName}: Usage: ?{ReplayCommandName} list [-all] [<count> | <start> <count>]");
                    return;
                }

                // The replay files are read on a worker thread, so that it doesn't hold up the mainloop.
                _mainloop.QueueThreadPoolWorkItem(
                    static state => state.Module.ListReplays(state.Player, state.ArenaName, state.BaseName, state.Start, state.Count),
                    (Module: this, Player: player, ArenaName: all ? null : arena.Name, BaseName: all ? null : arena.BaseName, Start: start, Count: count));
            }
            else
            {
                ReplayState state;
                string? fileName = null;
                double playbackPosition = 0;
                bool isPlaybackPaused = false;

                lock (ad.Lock)
                {
                    state = ad.State;
                    if (state == ReplayState.Recording || state == ReplayState.Playing)
                    {
                        fileName = ad.FileName;
                    }

                    if (state == ReplayState.Playing)
                    {
                        playbackPosition = ad.PlaybackPosition;
                        isPlaybackPaused = ad.IsPlaybackPaused;
                    }
                }

                switch (state)
                {
                    case ReplayState.None:
                        _chat.SendMessage(player, $"{ReplayCommandName}: Nothing is being played or recorded.");
                        break;

                    case ReplayState.Recording:
                        if (fileName is null)
                        {
                            _chat.SendMessage(player, $"{ReplayCommandName}: A recording is starting up. Please stand by.");
                        }
                        else
                        {
                            _chat.SendMessage(player, $"{ReplayCommandName}: A replay is being recorded to '{fileName}'.");
                        }

                        break;

                    case ReplayState.Playing:
                        if (fileName is null)
                        {
                            _chat.SendMessage(player, $"{ReplayCommandName}: A playback is starting up. Please stand by.");
                        }
                        else
                        {
                            _chat.SendMessage(player, $"{ReplayCommandName}: A replay is being played from '{fileName}', current position {playbackPosition:P}{(isPlaybackPaused ? " (paused)" : "")}.");
                        }
                        break;

                    default:
                        _chat.SendMessage(player, $"{ReplayCommandName}: The {nameof(ReplayModule)} module is in an invalid state.");
                        break;
                }
            }
        }

        /// <summary>
        /// Parses the arguments of <c>?replay list</c>: <c>[-all] [&lt;count&gt; | &lt;start&gt; &lt;count&gt;]</c>.
        /// </summary>
        /// <param name="arguments">The arguments, after "list".</param>
        /// <param name="all">Whether to list the replays of every arena.</param>
        /// <param name="start">Which replay to start from, where 1 is the first.</param>
        /// <param name="count">How many replays to list.</param>
        /// <returns><see langword="true"/> if the arguments are valid; otherwise <see langword="false"/>.</returns>
        private static bool TryParseListArguments(ReadOnlySpan<char> arguments, out bool all, out int start, out int count)
        {
            all = false;
            start = 1;
            count = DefaultReplayListCount;

            int numberCount = 0;
            int first = 0;
            int second = 0;

            foreach (Range range in arguments.Split(' '))
            {
                ReadOnlySpan<char> token = arguments[range].Trim();
                if (token.IsEmpty)
                    continue;

                if (token.Equals("-all", StringComparison.OrdinalIgnoreCase))
                {
                    all = true;
                    continue;
                }

                if (numberCount == 2 || !int.TryParse(token, out int value) || value < 1)
                    return false;

                if (numberCount++ == 0)
                    first = value;
                else
                    second = value;
            }

            if (numberCount == 1)
            {
                count = first;
            }
            else if (numberCount == 2)
            {
                start = first;
                count = second;
            }

            return true;
        }

        /// <summary>
        /// Sends a player a list of the replays in the recordings folder. This is done on a worker thread, since it reads the files.
        /// </summary>
        /// <remarks>
        /// The arena that a replay was recorded in is read from its file header, so it doesn't matter where in the recordings folder it was saved.
        /// Only complete replays, of a version that can be played, are listed. A recording in progress is left out.
        /// </remarks>
        /// <param name="player">The player to send the list to.</param>
        /// <param name="arenaName">The name of the arena to list the replays for, or <see langword="null"/> to list the replays of every arena.</param>
        /// <param name="baseName">The base name of the arena to list the replays for, or <see langword="null"/> to list the replays of every arena.</param>
        /// <param name="start">Which replay to start from, where 1 is the first.</param>
        /// <param name="count">How many replays to list.</param>
        private void ListReplays(Player player, string? arenaName, string? baseName, int start, int count)
        {
            List<ReplayListEntry> replays = [];

            try
            {
                if (Directory.Exists("recordings"))
                {
                    EnumerationOptions options = new() { RecurseSubdirectories = true, IgnoreInaccessible = true };

                    foreach (string path in Directory.EnumerateFiles("recordings", "*", options))
                    {
                        if (TryReadReplayListEntry(path, out ReplayListEntry entry)
                            && (baseName is null || entry.BaseName.Equals(baseName, StringComparison.OrdinalIgnoreCase)))
                        {
                            replays.Add(entry);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logManager.LogP(LogLevel.Warn, nameof(ReplayModule), player, $"Error listing replays. {ex.Message}");
                _chat.SendMessage(player, $"{ReplayCommandName}: Unable to list the replays.");
                return;
            }

            if (replays.Count == 0)
            {
                if (arenaName is null)
                    _chat.SendMessage(player, $"{ReplayCommandName}: There are no replays.");
                else
                    _chat.SendMessage(player, $"{ReplayCommandName}: There are no replays for arena '{arenaName}'.");

                return;
            }

            if (start > replays.Count)
            {
                _chat.SendMessage(player, $"{ReplayCommandName}: There are only {replays.Count} replays.");
                return;
            }

            // Newest first. With -all, grouped by arena.
            replays.Sort(arenaName is null ? s_compareReplaysByArena : s_compareReplaysByNewest);

            int end = start - 1 + Math.Min(count, replays.Count - (start - 1)); // Exclusive. Avoids overflowing for a large count.

            if (arenaName is null)
                _chat.SendMessage(player, $"{ReplayCommandName}: Replays {start}-{end} of {replays.Count}, by arena:");
            else
                _chat.SendMessage(player, $"{ReplayCommandName}: Replays {start}-{end} of {replays.Count} for arena '{arenaName}':");

            string? currentArenaName = null;

            for (int i = start - 1; i < end; i++)
            {
                ReplayListEntry entry = replays[i];

                if (arenaName is null && !string.Equals(currentArenaName, entry.ArenaName, StringComparison.OrdinalIgnoreCase))
                {
                    currentArenaName = entry.ArenaName;
                    _chat.SendMessage(player, $"{ReplayCommandName}: {currentArenaName}:");
                }

                // The end time is in ticks (hundredths of a second).
                TimeSpan length = TimeSpan.FromMilliseconds(entry.EndTime * 10L);
                int hours = (int)length.TotalHours;

                if (string.IsNullOrEmpty(entry.Recorder))
                {
                    if (hours > 0)
                        _chat.SendMessage(player, $"{ReplayCommandName}:   {entry.Name}  {entry.Recorded:yyyy-MM-dd HH:mm} UTC  {hours}:{length:mm\\:ss}");
                    else
                        _chat.SendMessage(player, $"{ReplayCommandName}:   {entry.Name}  {entry.Recorded:yyyy-MM-dd HH:mm} UTC  {length:m\\:ss}");
                }
                else
                {
                    if (hours > 0)
                        _chat.SendMessage(player, $"{ReplayCommandName}:   {entry.Name}  {entry.Recorded:yyyy-MM-dd HH:mm} UTC  {hours}:{length:mm\\:ss}  by {entry.Recorder}");
                    else
                        _chat.SendMessage(player, $"{ReplayCommandName}:   {entry.Name}  {entry.Recorded:yyyy-MM-dd HH:mm} UTC  {length:m\\:ss}  by {entry.Recorder}");
                }
            }

            if (end < replays.Count)
            {
                _chat.SendMessage(player, $"{ReplayCommandName}: {replays.Count - end} more. To see them: ?{ReplayCommandName} list{(arenaName is null ? " -all" : "")} {end + 1} {count}");
            }
        }

        /// <summary>
        /// Reads the header of a file in the recordings folder, for <see cref="ListReplays"/>.
        /// </summary>
        /// <param name="path">The path of the file.</param>
        /// <param name="entry">The replay's details, if it is a complete replay that can be played.</param>
        /// <returns><see langword="true"/> if the file is a complete replay that can be played; otherwise <see langword="false"/>.</returns>
        private static bool TryReadReplayListEntry(string path, out ReplayListEntry entry)
        {
            FileHeader fileHeader = new();

            try
            {
                // A recording in progress has the file open without sharing, so it fails to open here and is left out.
                using FileStream fileStream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                Span<byte> fileHeaderBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref fileHeader, 1));
                if (fileStream.ReadAtLeast(fileHeaderBytes, fileHeaderBytes.Length, throwOnEndOfStream: false) != fileHeaderBytes.Length)
                {
                    entry = default;
                    return false;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                entry = default;
                return false;
            }

            // Same checks as for playing it.
            if (!((ReadOnlySpan<byte>)fileHeader.Header).SequenceEqual("asssgame"u8)
                || (fileHeader.Version != FileVersion.ASSS && fileHeader.Version != FileVersion.Afluxion))
            {
                entry = default;
                return false;
            }

            string arenaName = ((ReadOnlySpan<byte>)fileHeader.ArenaName).ReadNullTerminatedString();
            string baseName = Arena.TryParseArenaName(arenaName, out ReadOnlySpan<char> baseNameSpan, out _) ? baseNameSpan.ToString() : arenaName;

            entry = new ReplayListEntry(
                Path.GetRelativePath("recordings", path).Replace(Path.DirectorySeparatorChar, '/'), // '/' works for ?replay play on any OS
                arenaName,
                baseName,
                fileHeader.Recorded,
                fileHeader.EndTime,
                ((ReadOnlySpan<byte>)fileHeader.Recorder).ReadNullTerminatedString());

            return true;
        }

        private static readonly Comparison<ReplayListEntry> s_compareReplaysByNewest = CompareReplaysByNewest;
        private static readonly Comparison<ReplayListEntry> s_compareReplaysByArena = CompareReplaysByArena;

        private static int CompareReplaysByNewest(ReplayListEntry x, ReplayListEntry y)
        {
            int result = y.Recorded.CompareTo(x.Recorded);
            if (result != 0)
                return result;

            return StringComparer.OrdinalIgnoreCase.Compare(x.Name, y.Name);
        }

        private static int CompareReplaysByArena(ReplayListEntry x, ReplayListEntry y)
        {
            int result = StringComparer.OrdinalIgnoreCase.Compare(x.ArenaName, y.ArenaName);
            if (result != 0)
                return result;

            return CompareReplaysByNewest(x, y);
        }

        private bool StartRecording(Arena arena, string path, Player? recorder, string? comments)
        {
            if (!arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return false;

            lock (ad.Lock)
            {
                if (ad.State != ReplayState.None || ad.RecorderQueue is not null)
                    return false;

                if (ad.RecorderTask is not null && !ad.RecorderTask.IsCompleted)
                    return false;

                // Get what the file header needs from the arena before changing any state, since getting the map checksum throws if the map isn't loaded.
                short specFreq = arena.SpecFreq;
                uint mapChecksum;

                try
                {
                    mapChecksum = _mapData.GetChecksum(arena, MapChecksumKey);
                }
                catch (InvalidOperationException ex)
                {
                    _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to start recording, could not get the map checksum. {ex.Message}");
                    return false;
                }

                BlockingCollection<RecordBuffer> recorderQueue = [];

                ad.State = ReplayState.Recording;
                ad.StartedBy = recorder?.Name;
                ad.RecorderQueue = recorderQueue;

                ServerTick started = ServerTick.Now;

                //
                // queue up starting info
                //

                // - security info (door/green seeds, and timestamp)
                QueueSecurityInfo(ad);

                // - players in the arena (enter events, attach state, crown state)
                QueuePlayers(arena, ad);

                // - active bricks
                //QueueBricks(arena, ad);

                // - ball info
                //QueueBallInfo(arena, ad);

                // - flags
                QueueFlagInfo(arena, ad);

                PlayerActionCallback.Register(arena, Callback_PlayerAction);
                ShipFreqChangeCallback.Register(arena, Callback_ShipFreqChange);
                KillCallback.Register(arena, Callback_Kill);
                ChatMessageCallback.Register(arena, Callback_ChatMessage);
                BricksPlacedCallback.Register(arena, Callback_BricksPlaced);
                BallPacketSentCallback.Register(arena, Callback_BallPacketSent);
                CrownToggledCallback.Register(arena, Callback_CrownToggled);
                FlagGameResetCallback.Register(arena, Callback_FlagGameReset);
                StaticFlagClaimedCallback.Register(arena, Callback_StaticFlagClaimed);
                FlagOnMapCallback.Register(arena, Callback_CarryFlagOnMap);
                FlagGainCallback.Register(arena, Callback_CarryFlagPickup);
                FlagLostCallback.Register(arena, Callback_CarryFlagDrop);
                AttachCallback.Register(arena, Callback_Attach);
                TurretKickoffCallback.Register(arena, Callback_TurretKickoff);
                C2SLatencyEstimateChangedCallback.Register(arena, Callback_C2SLatencyEstimateChanged);

                // The recorder task is given everything it needs, rather than reading it from the arena's data.
                // That way, it can finish writing the replay file after the arena is destroyed or the module is unloaded.
                Settings settings = ad.Settings;
                string? startedBy = ad.StartedBy;

                Task recorderTask = new(
                    () => DoRecording(arena, path, started, comments, recorderQueue, settings, startedBy, specFreq, mapChecksum),
                    TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach);

                ad.RecorderTask = recorderTask;

                lock (_recorderTasksLock)
                {
                    _recorderTasks.Add(recorderTask);
                }

                // Clean up once the task has completed.
                recorderTask.ContinueWith(
                    static (task, state) =>
                    {
                        var (module, arena, recorderQueue) = ((ReplayModule, Arena, BlockingCollection<RecordBuffer>))state!;
                        module._mainloop.QueueMainWorkItem(module._mainloopWorkItem_EndRecording, (arena, task, recorderQueue));
                    },
                    (this, arena, recorderQueue),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);

                recorderTask.Start(TaskScheduler.Default);

                return true;
            }

            void QueueSecurityInfo(ArenaData ad)
            {
                _securitySeedSync.GetCurrentSeedInfo(out uint greenSeed, out uint doorSeed, out uint timestamp);
                byte[] buffer = _recordBufferPool.Rent(SecuritySeedChange.Length);
                ref SecuritySeedChange change = ref MemoryMarshal.AsRef<SecuritySeedChange>(buffer.AsSpan(0, SecuritySeedChange.Length));
                ServerTick now = ServerTick.Now;
                change = new(now, greenSeed, doorSeed, (uint)(now - (ServerTick)timestamp));

                ad.RecorderQueue!.Add(new RecordBuffer(buffer, SecuritySeedChange.Length));
            }

            void QueuePlayers(Arena arena, ArenaData ad)
            {
                _playerData.Lock();

                try
                {
                    // Enter
                    foreach (Player player in _playerData.Players)
                    {
                        if (player.Arena == arena
                            && player.Status == PlayerState.Playing)
                        {
                            byte[] buffer = _recordBufferPool.Rent(Enter.Length);
                            ref Enter enter = ref MemoryMarshal.AsRef<Enter>(buffer.AsSpan(0, Enter.Length));
                            enter = new(ServerTick.Now, (short)player.Id, player.Name, player.Squad, player.Ship, player.Freq);

                            ad.RecorderQueue!.Add(new RecordBuffer(buffer, Enter.Length));
                        }
                    }

                    // Attach state (which players are attached to another player)
                    foreach (Player player in _playerData.Players)
                    {
                        if (player.Arena == arena
                            && player.Status == PlayerState.Playing
                            && player.Attached != -1)
                        {
                            byte[] buffer = _recordBufferPool.Rent(AttachChange.Length);
                            ref AttachChange attachChange = ref MemoryMarshal.AsRef<AttachChange>(buffer.AsSpan(0, AttachChange.Length));
                            attachChange = new(ServerTick.Now, (short)player.Id, player.Attached);

                            ad.RecorderQueue!.Add(new RecordBuffer(buffer, AttachChange.Length));
                        }
                    }

                    // Crown state (which players have a crown)
                    foreach (Player player in _playerData.Players)
                    {
                        if (player.Arena == arena
                            && player.Status == PlayerState.Playing
                            && player.Packet.HasCrown)
                        {
                            byte[] buffer = _recordBufferPool.Rent(CrownToggle.Length);
                            ref CrownToggle crownToggle = ref MemoryMarshal.AsRef<CrownToggle>(buffer.AsSpan(0, CrownToggle.Length));
                            crownToggle = new(ServerTick.Now, true, (short)player.Id);

                            ad.RecorderQueue!.Add(new RecordBuffer(buffer, CrownToggle.Length));
                        }
                    }

                    // C2S latency estimate
                    foreach (Player player in _playerData.Players)
                    {
                        if (player.Arena == arena
                            && player.Status == PlayerState.Playing
                            && player.Ship != ShipType.Spec
                            && _lagQuery.TryGetC2SMinLatencyEstimate(player, out uint c2sLatency))
                        {
                            RecordC2SLatencyEstimate(ad, player, c2sLatency);
                        }
                    }

                }
                finally
                {
                    _playerData.Unlock();
                }
            }

            //void QueueBricks(Arena arena, ArenaData ad)
            //{
            // TODO: this will require changes to the Bricks module:
            // - a way to get the current bricks
            // - a callback to record when brick(s) are placed
            // - a way to set bricks (with earlier timestamps) --> playback
            //}

            void QueueFlagInfo(Arena arena, ArenaData ad)
            {
                // static flags
                if (QueueStaticFlagFullUpdate(arena, ad))
                    return;

                // carry flags
                ICarryFlagGame? carryFlagGame = arena.GetInterface<ICarryFlagGame>();
                if (carryFlagGame is not null)
                {
                    try
                    {
                        short flagCount = carryFlagGame.GetFlagCount(arena);
                        if (flagCount <= 0)
                            return;

                        for (short flagId = 0; flagId < flagCount; flagId++)
                        {
                            if (!carryFlagGame.TryGetFlagInfo(arena, flagId, out IFlagInfo? flagInfo))
                                continue;

                            switch (flagInfo.State)
                            {
                                case FlagState.OnMap:
                                    QueueCarryFlagOnMap(ad, flagId, flagInfo.Location!.Value, flagInfo.Freq);
                                    break;

                                case FlagState.Carried:
                                    QueueCarryFlagPickup(ad, flagId, flagInfo.Carrier!);
                                    break;
                            }
                        }
                    }
                    finally
                    {
                        arena.ReleaseInterface(ref carryFlagGame);
                    }
                }
            }
        }

        private bool QueueStaticFlagFullUpdate(Arena arena, ArenaData ad)
        {
            IStaticFlagGame? staticFlagGame = arena.GetInterface<IStaticFlagGame>();
            if (staticFlagGame is null)
                return false;

            try
            {
                short flagCount = staticFlagGame.GetFlagCount(arena);
                if (flagCount > 0)
                {
                    Span<short> owners = stackalloc short[flagCount];
                    if (staticFlagGame.TryGetFlagOwners(arena, owners))
                    {
                        int ownersLength = flagCount * 2; // freq is an Int16
                        int eventLength = StaticFlagFullUpdate.Length + ownersLength;
                        byte[] buffer = _recordBufferPool.Rent(eventLength);
                        ref StaticFlagFullUpdate fullUpdate = ref MemoryMarshal.AsRef<StaticFlagFullUpdate>(buffer.AsSpan(0, StaticFlagFullUpdate.Length));
                        fullUpdate = new(ServerTick.Now, flagCount);
                        Span<Int16LittleEndian> fullUpdateOwners = MemoryMarshal.Cast<byte, Int16LittleEndian>(buffer.AsSpan(StaticFlagFullUpdate.Length, ownersLength));
                        for (int i = 0; i < flagCount; i++)
                        {
                            fullUpdateOwners[i] = owners[i];
                        }

                        ad.RecorderQueue!.Add(new RecordBuffer(buffer, eventLength));
                        return true;
                    }
                }

                return false;
            }
            finally
            {
                arena.ReleaseInterface(ref staticFlagGame);
            }
        }

        private static void QueueCarryFlagOnMap(ArenaData ad, short flagId, TileCoordinates coordinates, short freq)
        {
            byte[] buffer = _recordBufferPool.Rent(CarryFlagOnMap.Length);
            ref CarryFlagOnMap onMap = ref MemoryMarshal.AsRef<CarryFlagOnMap>(buffer.AsSpan(0, CarryFlagOnMap.Length));
            onMap = new(ServerTick.Now, flagId, coordinates.X, coordinates.Y, freq);
            ad.RecorderQueue!.Add(new RecordBuffer(buffer, CarryFlagOnMap.Length));
        }

        private static void QueueCarryFlagPickup(ArenaData ad, short flagId, Player player)
        {
            byte[] buffer = _recordBufferPool.Rent(CarryFlagPickup.Length);
            ref CarryFlagPickup pickup = ref MemoryMarshal.AsRef<CarryFlagPickup>(buffer.AsSpan(0, CarryFlagPickup.Length));
            pickup = new(ServerTick.Now, flagId, (short)player.Id);
            ad.RecorderQueue!.Add(new RecordBuffer(buffer, CarryFlagPickup.Length));
        }

        private bool StopRecording(Arena arena)
        {
            if (!arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return false;

            lock (ad.Lock)
            {
                if (ad.State != ReplayState.Recording || ad.RecorderQueue is null || ad.RecorderQueue.IsAddingCompleted)
                    return false;

                PlayerActionCallback.Unregister(arena, Callback_PlayerAction);
                ShipFreqChangeCallback.Unregister(arena, Callback_ShipFreqChange);
                KillCallback.Unregister(arena, Callback_Kill);
                ChatMessageCallback.Unregister(arena, Callback_ChatMessage);
                BricksPlacedCallback.Unregister(arena, Callback_BricksPlaced);
                BallPacketSentCallback.Unregister(arena, Callback_BallPacketSent);
                CrownToggledCallback.Unregister(arena, Callback_CrownToggled);
                FlagGameResetCallback.Unregister(arena, Callback_FlagGameReset);
                StaticFlagClaimedCallback.Unregister(arena, Callback_StaticFlagClaimed);
                FlagOnMapCallback.Unregister(arena, Callback_CarryFlagOnMap);
                FlagGainCallback.Unregister(arena, Callback_CarryFlagPickup);
                FlagLostCallback.Unregister(arena, Callback_CarryFlagDrop);
                AttachCallback.Unregister(arena, Callback_Attach);
                TurretKickoffCallback.Unregister(arena, Callback_TurretKickoff);
                C2SLatencyEstimateChangedCallback.Unregister(arena, Callback_C2SLatencyEstimateChanged);

                ad.RecorderQueue.CompleteAdding();
                return true;
            }
        }

        /// <summary>
        /// Writes a recording to a replay file. This is the body of the recorder task.
        /// </summary>
        /// <remarks>
        /// It doesn't use the arena's data. Everything it needs is passed in when the recording is started.
        /// That way, it can finish writing the replay file after the arena is destroyed or the module is unloaded.
        /// </remarks>
        private void DoRecording(
            Arena arena,
            string path,
            ServerTick started,
            string? comments,
            BlockingCollection<RecordBuffer> recorderQueue,
            Settings settings,
            string? startedBy,
            short specFreq,
            uint mapChecksum)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                LogAndNotify(arena, settings.NotifyRecordingError, startedBy, "Missing path of replay to record.");
                path = Path.Combine("recordings", $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{arena.Name}");
            }
            else if (!path.StartsWith("recordings", StringComparison.OrdinalIgnoreCase)
                || path.Length <= ("recordings".Length + 1)
                || (path["recordings".Length] != Path.DirectorySeparatorChar && path["recordings".Length] != Path.AltDirectorySeparatorChar))
            {
                path = Path.Combine("recordings", path);
            }

            // Create the directory if it doesn't exist.
            try
            {
                string? directory = Path.GetDirectoryName(path);
                if (directory is not null)
                {
                    Directory.CreateDirectory(directory);
                }
            }
            catch (Exception ex)
            {
                LogAndNotify(arena, settings.NotifyRecordingError, startedBy, $"Unable to create directory for replay file '{path}'.", ex);
                return;
            }

            // Create the file.
            FileStream fileStream;

            try
            {
                fileStream = new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex)
            {
                LogAndNotify(arena, settings.NotifyRecordingError, startedBy, $"Unable to create replay file '{path}'.", ex);
                return;
            }

            Notify(arena, settings.NotifyRecording, $"Started recording '{path}'.", startedBy);

            try
            {
                if (arena.TryGetExtraData(_adKey, out ArenaData? ad))
                {
                    lock (ad.Lock)
                    {
                        // Only if the arena still has this recording.
                        if (ad.RecorderQueue == recorderQueue)
                            ad.FileName = path;
                    }
                }

                int commentsLength = comments is not null ? StringUtils.DefaultEncoding.GetByteCount(comments) + 1 : 0;

                // Write the file header (though only have partial data and will have to update it at the end).
                FileHeader fileHeader = new()
                {
                    Header = "ass$game", // The $ temporary, we will update it at the end.
                    Version = FileVersion.Current,
                    Offset = (uint)FileHeader.Length + (uint)commentsLength,
                    Events = 0, // This will be updated at the end.
                    EndTime = 0, // This will be updated at the end.
                    MaxPlayerId = 0, // This will be updated at the end.
                    SpecFreq = (uint)specFreq,
                    Recorded = DateTimeOffset.UtcNow,
                    MapChecksum = mapChecksum,
                    Recorder = startedBy,
                    ArenaName = arena.Name
                };

                Span<byte> fileHeaderBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref fileHeader, 1));

                try
                {
                    fileStream.Write(fileHeaderBytes);
                }
                catch (Exception ex)
                {
                    throw new Exception("Unable to write file header.", ex);
                }

                // Write the file header comments.
                if (commentsLength > 0)
                {
                    byte[] commentsBuffer = ArrayPool<byte>.Shared.Rent(commentsLength);
                    try
                    {
                        Span<byte> commentsSpan = commentsBuffer.AsSpan(0, commentsLength);
                        int numBytes = StringUtils.WriteNullTerminatedString(commentsSpan, comments);
                        if (numBytes != commentsLength)
                        {
                            throw new Exception($"Encoding resulted in {numBytes} bytes when {commentsLength} bytes were expected.");
                        }

                        fileStream.Write(commentsSpan);
                    }
                    catch (Exception ex)
                    {
                        throw new Exception($"Unable to write file header (comments).", ex);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(commentsBuffer, true);
                    }
                }

                // Open the gzip stream.
                using GZipStream gzStream = new(fileStream, CompressionLevel.Optimal);

                uint eventCount = 0;
                int maxPlayerId = 0;

                // Write events.
                while (!recorderQueue.IsCompleted)
                {
                    if (!recorderQueue.TryTake(out RecordBuffer recordBuffer, -1))
                        continue;

                    try
                    {
                        Span<byte> eventBytes = recordBuffer.Buffer.AsSpan(0, recordBuffer.Length);
                        ref EventHeader eventHeader = ref MemoryMarshal.AsRef<EventHeader>(eventBytes);

                        // Normalize events to start from 0.
                        eventHeader.Ticks = (ServerTick)(eventHeader.Ticks - started);

                        if (eventHeader.Type == EventType.PositionWrapper)
                        {
                            ref PositionWrapper positionEvent = ref MemoryMarshal.AsRef<PositionWrapper>(eventBytes);
                            positionEvent.PositionPacket.Time = (ServerTick)(positionEvent.PositionPacket.Time - started);
                        }
                        else if (eventHeader.Type == EventType.PositionWithExtraWrapper)
                        {
                            ref PositionWithExtraWrapper positionEvent = ref MemoryMarshal.AsRef<PositionWithExtraWrapper>(eventBytes);
                            positionEvent.PositionPacket.Time = (ServerTick)(positionEvent.PositionPacket.Time - started);
                        }
                        else if (eventHeader.Type == EventType.Enter)
                        {
                            // Keep track of the maximum playerId so that it can be written to the header when the recording is complete.
                            ref Enter enter = ref MemoryMarshal.AsRef<Enter>(eventBytes);
                            if (enter.PlayerId > maxPlayerId)
                                maxPlayerId = enter.PlayerId;
                        }
                        else if (eventHeader.Type == EventType.Brick)
                        {
                            ref Brick brick = ref MemoryMarshal.AsRef<Brick>(eventBytes);
                            brick.BrickData.StartTime = (ServerTick)(brick.BrickData.StartTime - started);
                        }
                        else if (eventHeader.Type == EventType.BallPacket)
                        {
                            ref BallPacketWrapper ballPacketWrapper = ref MemoryMarshal.AsRef<BallPacketWrapper>(eventBytes);
                            if (ballPacketWrapper.BallPacket.Time != 0)
                            {
                                ballPacketWrapper.BallPacket.Time = (ServerTick)(ballPacketWrapper.BallPacket.Time - started);
                            }
                        }

                        // Write the event.
                        try
                        {
                            gzStream.Write(eventBytes);
                        }
                        catch (Exception ex)
                        {
                            throw new Exception($"Unable to write event of type {eventHeader.Type}.", ex);
                        }

                        eventCount++;
                    }
                    finally
                    {
                        _recordBufferPool.Return(recordBuffer.Buffer, true);
                    }
                }

                // Update the file header.
                fileHeader.Header = "asssgame";
                fileHeader.Events = eventCount;
                fileHeader.EndTime = (uint)(ServerTick.Now - started);
                fileHeader.MaxPlayerId = (uint)maxPlayerId;

                // Write the updated file header to the file.
                long originalPosition = fileStream.Position;
                fileStream.Position = 0;

                try
                {
                    fileStream.Write(fileHeaderBytes);
                }
                catch (Exception ex)
                {
                    throw new Exception("Unable to edit file header.", ex);
                }

                fileStream.Position = originalPosition;
            }
            catch (Exception ex)
            {
                LogAndNotify(arena, settings.NotifyRecordingError, startedBy, $"Error recording to '{path}'.", ex);
            }
            finally
            {
                fileStream.Dispose();

                Notify(arena, settings.NotifyRecording, $"Stopped recording '{path}'.", startedBy);
            }
        }

        /// <summary>
        /// Performs cleanup when a recording ends.
        /// </summary>
        /// <remarks>
        /// This is executed on the mainloop thread since the mainloop thread is the producer.
        /// It is important that it's done on the mainloop thread because the <see cref="Packet_Position"/> method is registered globally and occurs on the mainloop thread.
        /// It's queued by a continuation of the recorder task, so the task has completed.
        /// </remarks>
        /// <param name="state">The arena, and the recording's task and queue.</param>
        private void MainloopWorkItem_EndRecording((Arena Arena, Task Task, BlockingCollection<RecordBuffer> Queue) state)
        {
            Debug.Assert(_mainloop.IsMainloop);

            (Arena arena, Task recorderTask, BlockingCollection<RecordBuffer> recorderQueue) = state;

            // The arena may not have this recording anymore (e.g., the arena was destroyed, or the module was unloaded).
            if (arena.TryGetExtraData(_adKey, out ArenaData? ad))
            {
                lock (ad.Lock)
                {
                    if (ad.RecorderTask == recorderTask)
                    {
                        // Make sure callbacks are unregistered and the queue is marked as complete for adding.
                        // If the recording was told to stop, then this will have already been done and calling it again will do nothing.
                        // If the recording errored out, then this will bring it into the state we're expecting.
                        StopRecording(arena);

                        ad.State = ReplayState.None;
                        ad.FileName = null;
                        ad.StartedBy = null;
                        ad.RecorderQueue = null;
                        ad.RecorderTask = null;
                    }
                }
            }

            // If there are any remaining queued items, make sure to return their buffers to the pool.
            if (!recorderQueue.IsAddingCompleted)
                recorderQueue.CompleteAdding();

            while (recorderQueue.TryTake(out RecordBuffer recordBuffer))
            {
                _recordBufferPool.Return(recordBuffer.Buffer, true);
            }

            recorderQueue.Dispose();

            lock (_recorderTasksLock)
            {
                _recorderTasks.Remove(recorderTask);
            }
        }

        private bool StartPlayback(Arena arena, string path, Player? startedBy)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return false;

            lock (ad.Lock)
            {
                if (ad.State != ReplayState.None)
                    return false;

                if (ad.PlaybackTask is not null && !ad.PlaybackTask.IsCompleted)
                    return false;

                ad.State = ReplayState.Playing;
                ad.StartedBy = startedBy?.Name;
                ad.PlaybackPosition = 0;
                ad.IsPlaybackPaused = false;

                // make sure the queue is empty before we start
                while (ad.PlaybackQueue.TryTake(out _)) { }

                // Tell the Balls module to remove any balls.
                // This prevents the Balls module from sending ball position update packets which would interfere with ball events in the replay.
                _balls.TrySetBallCount(arena, 0);

                ICarryFlagGame? carryFlagGame = arena.GetInterface<ICarryFlagGame>();
                if (carryFlagGame is not null)
                {
                    try
                    {
                        // Stop any existing carry flag game and DON'T allow it to automatically restart.
                        carryFlagGame.ResetGame(arena, -1, 0, false);
                    }
                    finally
                    {
                        arena.ReleaseInterface(ref carryFlagGame);
                    }
                }

                ad.PlaybackTask = Task.Factory.StartNew(
                    () =>
                    {
                        DoPlayback(arena, path);
                        _mainloop.QueueMainWorkItem(MainloopWorkitem_EndPlayback, arena);
                    },
                    TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach);

                return true;
            }
        }

        private bool StopPlayback(Arena arena)
        {
            if (!arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return false;

            lock (ad.Lock)
            {
                if (ad.State != ReplayState.Playing)
                    return false;

                ad.PlaybackQueue.Add(PlaybackCommand.Stop);
                return true;
            }
        }

        private void DoPlayback(Arena arena, string path)
        {
            if (!arena.TryGetExtraData(_adKey, out ArenaData? ad))
            {
                LogAndNotify(arena, NotifyOption.None, "Missing ArenaData.");
                return;
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                LogAndNotify(arena, ad.Settings.NotifyPlaybackError, "Missing path of replay to play.");
                return;
            }
            else if (!path.StartsWith("recordings", StringComparison.OrdinalIgnoreCase)
                || path.Length <= ("recordings".Length + 1)
                || (path["recordings".Length] != Path.DirectorySeparatorChar && path["recordings".Length] != Path.AltDirectorySeparatorChar))
            {
                path = Path.Combine("recordings", path);
            }

            // Try to open the file.
            FileStream fileStream;

            try
            {
                fileStream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (Exception ex)
            {
                LogAndNotify(arena, ad.Settings.NotifyPlaybackError, $"Unable to open replay file '{path}'.", ex);
                return;
            }

            try
            {
                lock (ad.Lock)
                {
                    ad.FileName = path;
                }

                // Try to read the file header.
                FileHeader fileHeader = new();

                try
                {
                    Span<byte> fileHeaderBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref fileHeader, 1));
                    if (ReadFromStream(fileStream, fileHeaderBytes) != fileHeaderBytes.Length)
                    {
                        LogAndNotify(arena, ad.Settings.NotifyPlaybackError, $"File is not a replay.");
                        return;
                    }
                }
                catch (Exception ex)
                {
                    LogAndNotify(arena, ad.Settings.NotifyPlaybackError, $"Unable to read file header.", ex);
                    return;
                }

                ReadOnlySpan<byte> headerBytes = ((ReadOnlySpan<byte>)fileHeader.Header).SliceNullTerminated();
                Span<char> headerChars = stackalloc char[StringUtils.DefaultEncoding.GetCharCount(headerBytes)];
                int decodedCharCount = StringUtils.DefaultEncoding.GetChars(headerBytes, headerChars);
                Debug.Assert(decodedCharCount == headerChars.Length);

                if (!MemoryExtensions.Equals(headerChars, "asssgame", StringComparison.Ordinal))
                {
                    LogAndNotify(arena, ad.Settings.NotifyPlaybackError, $"File is not a replay.");
                    return;
                }
                else if (fileHeader.Version != FileVersion.ASSS && fileHeader.Version != FileVersion.Afluxion)
                {
                    LogAndNotify(arena, ad.Settings.NotifyPlaybackError, $"Unsupported replay version.");
                    return;
                }
                else if (ad.Settings.PlaybackMapCheckEnabled
                    && fileHeader.MapChecksum != _mapData.GetChecksum(arena, MapChecksumKey))
                {
                    LogAndNotify(arena, ad.Settings.NotifyPlaybackError, $"The map in the arena does not match the replay's.");
                    return;
                }
                else if (ad.Settings.PlaybackSpecFreqCheckEnabled
                    && (short)fileHeader.SpecFreq != arena.SpecFreq)
                {
                    LogAndNotify(arena, ad.Settings.NotifyPlaybackError, $"The arena spec freq ({arena.SpecFreq}) does not match the replay's ({(short)fileHeader.SpecFreq}).");
                    return;
                }

                // Notify the arena that playback is starting.
                if (ad.Settings.NotifyPlayback != NotifyOption.None)
                {
                    StringBuilder sb = _objectPoolManager.StringBuilderPool.Get();

                    try
                    {
                        // Info
                        sb.Append($"Starting playback of '{path}' recorded ");

                        ReadOnlySpan<byte> arenaNameBytes = ((ReadOnlySpan<byte>)fileHeader.ArenaName).SliceNullTerminated();
                        Span<char> arenaNameChars = stackalloc char[StringUtils.DefaultEncoding.GetCharCount(arenaNameBytes)];
                        decodedCharCount = StringUtils.DefaultEncoding.GetChars(arenaNameBytes, arenaNameChars);
                        Debug.Assert(decodedCharCount == arenaNameChars.Length);

                        if (!MemoryExtensions.IsWhiteSpace(arenaNameChars))
                            sb.Append($"in arena {arenaNameChars} ");

                        ReadOnlySpan<byte> recorderBytes = ((ReadOnlySpan<byte>)fileHeader.Recorder).SliceNullTerminated();
                        Span<char> recorderChars = stackalloc char[StringUtils.DefaultEncoding.GetCharCount(recorderBytes)];
                        decodedCharCount = StringUtils.DefaultEncoding.GetChars(recorderBytes, recorderChars);
                        Debug.Assert(decodedCharCount == recorderChars.Length);

                        if (!MemoryExtensions.IsWhiteSpace(recorderChars))
                            sb.Append($"by {recorderChars} ");

                        sb.Append($"on {fileHeader.Recorded}");

                        Notify(arena, ad.Settings.NotifyPlayback, sb);

                        // Comments
                        int commentsBytesRemaining = (int)fileHeader.Offset - FileHeader.Length;
                        if (commentsBytesRemaining > 0 && ad.Settings.PlaybackPrintComments)
                        {
                            Span<byte> buffer = stackalloc byte[ChatPacket.MaxMessageBytes];
                            Span<char> textBuffer = stackalloc char[ChatPacket.MaxMessageChars];

                            sb.Clear();

                            while (commentsBytesRemaining > 0)
                            {
                                int bytesRead = ReadFromStream(fileStream, buffer[..commentsBytesRemaining]);
                                if (bytesRead == 0)
                                    break;

                                int charsWritten = StringUtils.DefaultEncoding.GetChars(buffer[..bytesRead], textBuffer);
                                sb.Append(textBuffer[..charsWritten]);

                                commentsBytesRemaining -= bytesRead;
                            }

                            // TOOD: try to split the comments into multiple lines? look for new lines?

                            Notify(arena, ad.Settings.NotifyPlayback, sb);
                        }
                    }
                    finally
                    {
                        _objectPoolManager.StringBuilderPool.Return(sb);
                    }
                }

                // Move to where the events begin.
                try
                {
                    fileStream.Seek(fileHeader.Offset, SeekOrigin.Begin);
                }
                catch (Exception ex)
                {
                    LogAndNotify(arena, ad.Settings.NotifyPlaybackError, $"Unable to seek to the beginning of the events.", ex);
                    return;
                }

                // The events are compressed with gzip. Initialize the stream to decompress and read from.
                GZipStream? gzStream;

                try
                {
                    gzStream = new(fileStream, CompressionMode.Decompress, true);
                }
                catch (Exception ex)
                {
                    LogAndNotify(arena, ad.Settings.NotifyPlaybackError, $"Error opening gzip stream.", ex);
                    return;
                }

                try
                {
                    // Lock everyone watching to spectator mode.
                    LockAllSpec(arena); // TODO: does this need to be done on the mainloop? If so, then we'll need to wait for it to complete too.

                    Span<byte> buffer = stackalloc byte[MaxRecordBuffer]; // no event can be larger than this
                    buffer.Clear();

                    ref EventHeader head = ref MemoryMarshal.AsRef<EventHeader>(buffer);

                    // for reading variable length events
                    ref Chat chat = ref MemoryMarshal.AsRef<Chat>(buffer);
                    ref StaticFlagFullUpdate staticFlagFullUpdate = ref MemoryMarshal.AsRef<StaticFlagFullUpdate>(buffer);

                    ServerTick started = ServerTick.Now;
                    ServerTick? paused = null;

                    int readLength = 0;

                    while (true)
                    {
                        // Check if there is a command.
                        if (ad.PlaybackQueue.TryTake(out PlaybackCommand command, paused is null ? 0 : -1))
                        {
                            if (command == PlaybackCommand.Stop)
                            {
                                break;
                            }
                            else if (command == PlaybackCommand.Pause)
                            {
                                bool changed = false;

                                lock (ad.Lock)
                                {
                                    if (!ad.IsPlaybackPaused)
                                    {
                                        ad.IsPlaybackPaused = true;
                                        changed = true;
                                    }
                                }

                                if (changed)
                                {
                                    paused = ServerTick.Now;
                                    Notify(arena, ad.Settings.NotifyPlayback, "Playback paused.");
                                }

                                continue;
                            }
                            else if (command == PlaybackCommand.Resume)
                            {
                                bool changed = false;

                                lock (ad.Lock)
                                {
                                    if (ad.IsPlaybackPaused)
                                    {
                                        ad.IsPlaybackPaused = false;
                                        changed = true;
                                    }
                                }

                                if (changed)
                                {
                                    started += (uint)(ServerTick.Now - paused!.Value);
                                    paused = null;
                                    Notify(arena, ad.Settings.NotifyPlayback, "Playback resumed.");
                                }
                            }
                        }

                        if (readLength == 0)
                        {
                            // Try to read the next event.

                            try
                            {
                                // Read the event header.
                                if ((readLength += ReadFromStream(gzStream, buffer[..EventHeader.Length])) != EventHeader.Length)
                                {
                                    // no more events
                                    return;
                                }

                                // Read the rest of the event.
                                switch (head.Type)
                                {
                                    case EventType.Null:
                                        break;

                                    case EventType.Enter:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..Enter.Length])) != Enter.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for an {EventType.Enter} event.");
                                            return;
                                        }

                                        break;

                                    case EventType.Leave:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..Leave.Length])) != Leave.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {EventType.Leave} event.");
                                            return;
                                        }
                                        break;

                                    case EventType.ShipChange:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..ShipChange.Length])) != ShipChange.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {EventType.ShipChange} event.");
                                            return;
                                        }
                                        break;

                                    case EventType.FreqChange:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..FreqChange.Length])) != FreqChange.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {EventType.FreqChange} event.");
                                            return;
                                        }
                                        break;

                                    case EventType.Kill:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..Kill.Length])) != Kill.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {EventType.Kill} event.");
                                            return;
                                        }
                                        break;

                                    case EventType.Chat:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..Chat.Length])) != Chat.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {EventType.Chat} event.");
                                            return;
                                        }

                                        // The message comes next, but it is variable in length.
                                        if (chat.MessageLength < 1 || chat.MessageLength >= 512)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Bad message length in {EventType.Chat} event.");
                                            return;
                                        }

                                        if ((readLength += ReadFromStream(gzStream, buffer.Slice(Chat.Length, chat.MessageLength))) != Chat.Length + chat.MessageLength)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {EventType.Chat} event message.");
                                            return;
                                        }

                                        break;

                                    case EventType.Position:
                                        // The position event is variable in length.
                                        // The first byte after the EventHeader (the Type field) actually holds the length.
                                        if ((readLength += ReadFromStream(gzStream, buffer.Slice(EventHeader.Length, 1))) != EventHeader.Length + 1)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {EventType.Position} event.");
                                            return;
                                        }

                                        int length = buffer[EventHeader.Length];
                                        if (length != 22 && length != 24 && length != 32)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Bad length in {EventType.Position} event.");
                                            return;
                                        }

                                        if ((readLength += ReadFromStream(gzStream, buffer.Slice(EventHeader.Length + 1, length - 1))) != EventHeader.Length + length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {EventType.Position} event.");
                                            return;
                                        }

                                        // Always send a buffer big enough to for a full length Position. This will make it easier to read.
                                        if (readLength < Position.Length)
                                        {
                                            int extra = Position.Length - readLength;
                                            buffer.Slice(EventHeader.Length + length, extra).Clear(); // zero the extra bytes to be nice
                                            readLength += extra;
                                        }

                                        break;

                                    case EventType.Packet:
                                        break; // TODO:

                                    case EventType.Brick:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..Brick.Length])) != Brick.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {EventType.Brick} event.");
                                            return;
                                        }

                                        // Adjust from a normalized time to a time relative to the playback start.
                                        ref Brick brick = ref MemoryMarshal.AsRef<Brick>(buffer);
                                        brick.BrickData.StartTime = started + brick.BrickData.StartTime;

                                        break;

                                    case EventType.BallFire:
                                    case EventType.BallCatch:
                                        break;

                                    case EventType.BallPacket:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..BallPacketWrapper.Length])) != BallPacketWrapper.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {EventType.BallPacket} event.");
                                            return;
                                        }

                                        ref BallPacketWrapper ballPacketWrapper = ref MemoryMarshal.AsRef<BallPacketWrapper>(buffer);
                                        if (ballPacketWrapper.BallPacket.Time != 0)
                                        {
                                            // Convert the normalized time to be relative to the start time.
                                            ballPacketWrapper.BallPacket.Time = started + ballPacketWrapper.BallPacket.Time;
                                        }

                                        break;

                                    case EventType.BallGoal:
                                    case EventType.ArenaMessage: // investigate why this was created? instead of using the chat event?
                                        break; // TODO:

                                    case EventType.CrownToggleOn:
                                    case EventType.CrownToggleOff:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..CrownToggle.Length])) != CrownToggle.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {head.Type} event.");
                                            return;
                                        }
                                        break;

                                    case EventType.StaticFlagFullUpdate:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..StaticFlagFullUpdate.Length])) != StaticFlagFullUpdate.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {head.Type} event.");
                                            return;
                                        }

                                        short flagCount = staticFlagFullUpdate.FlagCount;
                                        int flagOwnerByteLength = flagCount * 2;
                                        if ((readLength += ReadFromStream(gzStream, buffer.Slice(StaticFlagFullUpdate.Length, flagOwnerByteLength))) != StaticFlagFullUpdate.Length + flagOwnerByteLength)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {EventType.StaticFlagFullUpdate} event with {flagCount} flags.");
                                            return;
                                        }

                                        break;

                                    case EventType.StaticFlagClaimed:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..StaticFlagClaimed.Length])) != StaticFlagClaimed.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {head.Type} event.");
                                            return;
                                        }
                                        break;

                                    case EventType.CarryFlagGameReset:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..CarryFlagGameReset.Length])) != CarryFlagGameReset.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {head.Type} event.");
                                            return;
                                        }
                                        break;

                                    case EventType.CarryFlagOnMap:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..CarryFlagOnMap.Length])) != CarryFlagOnMap.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {head.Type} event.");
                                            return;
                                        }
                                        break;

                                    case EventType.CarryFlagPickup:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..CarryFlagPickup.Length])) != CarryFlagPickup.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {head.Type} event.");
                                            return;
                                        }
                                        break;

                                    case EventType.CarryFlagDrop:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..CarryFlagDrop.Length])) != CarryFlagDrop.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {head.Type} event.");
                                            return;
                                        }
                                        break;

                                    case EventType.SecuritySeedChange:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..SecuritySeedChange.Length])) != SecuritySeedChange.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {head.Type} event.");
                                            return;
                                        }
                                        break;

                                    case EventType.AttachChange:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..AttachChange.Length])) != AttachChange.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {head.Type} event.");
                                            return;
                                        }
                                        break;

                                    case EventType.TurretKickoff:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..TurretKickoff.Length])) != TurretKickoff.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {head.Type} event.");
                                            return;
                                        }
                                        break;

                                    case EventType.PositionWrapper:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..PositionWrapper.Length])) != PositionWrapper.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {head.Type} event.");
                                            return;
                                        }

                                        // Adjust from a normalized time to a time relative to the playback start.
                                        ref PositionWrapper positionWrapper = ref MemoryMarshal.AsRef<PositionWrapper>(buffer);
                                        positionWrapper.PositionPacket.Time = started + positionWrapper.PositionPacket.Time;

                                        break;

                                    case EventType.PositionWithExtraWrapper:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..PositionWithExtraWrapper.Length])) != PositionWithExtraWrapper.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {head.Type} event.");
                                            return;
                                        }

                                        // Adjust from a normalized time to a time relative to the playback start.
                                        ref PositionWithExtraWrapper positionWithExtraWrapper = ref MemoryMarshal.AsRef<PositionWithExtraWrapper>(buffer);
                                        positionWithExtraWrapper.PositionPacket.Time = started + positionWithExtraWrapper.PositionPacket.Time;

                                        break;

                                    case EventType.C2SLatencyEstimateChanged:
                                        if ((readLength += ReadFromStream(gzStream, buffer[EventHeader.Length..C2SLatencyEstimateChange.Length])) != C2SLatencyEstimateChange.Length)
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to read enough bytes for a {head.Type} event.");
                                            return;
                                        }
                                        break;

                                    default:
                                        _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unknown event type {head.Type}.");
                                        return;
                                }
                            }
                            catch (Exception ex)
                            {
                                LogAndNotify(arena, ad.Settings.NotifyPlaybackError, "Unable to read event.", ex);
                                return;
                            }
                        }

                        // We have an event.
                        ServerTick now = ServerTick.Now;

                        lock (ad.Lock)
                        {
                            ad.PlaybackPosition = (now - started) / (double)fileHeader.EndTime;
                        }

                        // Check if it's time for the event to be processed.
                        if (now - started < head.Ticks)
                        {
                            // Not yet time to process the event.
                            // Normally, events will occur at a rate faster than the granularity of sleeping,
                            // at least on Windows, which is approximately 15.625 ms (1000 ms / 64).
                            // So, using a SpinWait since we expect to be doing lots of work pretty much continuously.
                            int waitMs = (int)(head.Ticks - (now - started)) * 10;
                            //_logManager.LogA(LogLevel.Drivel, nameof(ReplayModule), arena, $"ticks {head.Ticks} waiting for {waitMs} ms");
                            SpinWait.SpinUntil(ad.HasPlaybackCommandFunc, waitMs);
                            continue;
                        }

                        // Queue up the event to be processed by the mainloop thread.
                        byte[] playbackBytes = _recordBufferPool.Rent(readLength);
                        buffer[..readLength].CopyTo(playbackBytes);

                        _mainloop.QueueMainWorkItem(
                            ProcessPlaybackEvent, // TODO: does this allocate a delegate once or once per call? might need to cache the delegate to reduce allocations
                            new PlaybackBuffer(arena, playbackBytes, readLength));

                        // Signal to read the next event.
                        readLength = 0;
                    }
                }
                finally
                {
                    gzStream.Dispose();
                    gzStream = null;

                    _mainloop.WaitForMainWorkItemDrain();

                    // Make sure all faked players leave.
                    foreach (Player player in ad.PlayerIdMap.Values)
                    {
                        _fake.EndFaked(player);
                    }

                    ad.PlayerIdMap.Clear();

                    _securitySeedSync.RemoveArenaOverride(arena);

                    // TODO: remove balls

                    Notify(arena, ad.Settings.NotifyPlayback, "Playback stopped.");

                    UnlockAllSpec(arena);
                }
            }
            finally
            {
                fileStream.Dispose();
            }

            void ProcessPlaybackEvent(PlaybackBuffer playbackBuffer)
            {
                try
                {
                    Arena arena = playbackBuffer.Arena;
                    if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                        return;

                    Span<byte> buffer = playbackBuffer.Buffer.AsSpan(0, playbackBuffer.Length);
                    ref EventHeader head = ref MemoryMarshal.AsRef<EventHeader>(buffer);
                    ServerTick now = ServerTick.Now;
                    Player? player;

                    switch (head.Type)
                    {
                        case EventType.Null:
                            break;

                        case EventType.Enter:
                            ref Enter enter = ref MemoryMarshal.AsRef<Enter>(buffer);

                            ReadOnlySpan<byte> nameBytes = ((ReadOnlySpan<byte>)enter.Name).SliceNullTerminated();
                            Span<char> name = stackalloc char[StringUtils.DefaultEncoding.GetCharCount(nameBytes) + 1];
                            name[0] = '~';
                            int decodedCharCount = StringUtils.DefaultEncoding.GetChars(nameBytes, name[1..]);
                            Debug.Assert(decodedCharCount == name.Length - 1);

                            if (ad.PlayerIdMap.ContainsKey(enter.PlayerId))
                            {
                                _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Duplicate Enter event for player {enter.PlayerId} '{name}'.");
                                break;
                            }

                            player = _fake.CreateFakePlayer(name, arena, enter.Ship, enter.Freq);
                            if (player is not null)
                            {
                                ad.PlayerIdMap.Add(enter.PlayerId, player);
                            }
                            break;

                        case EventType.Leave:
                            ref Leave leave = ref MemoryMarshal.AsRef<Leave>(buffer);

                            if (ad.PlayerIdMap.Remove(leave.PlayerId, out player))
                            {
                                _fake.EndFaked(player);
                            }
                            else
                            {
                                _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Leave event for non-existent PlayerId {leave.PlayerId}.");
                            }
                            break;

                        case EventType.ShipChange:
                            ref ShipChange shipChange = ref MemoryMarshal.AsRef<ShipChange>(buffer);

                            if (ad.PlayerIdMap.TryGetValue(shipChange.PlayerId, out player))
                            {
                                _game.SetShipAndFreq(player, shipChange.NewShip, shipChange.NewFreq);
                            }
                            else
                            {
                                _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"ShipChange event for non-existent PlayerId {shipChange.PlayerId}.");
                            }
                            break;

                        case EventType.FreqChange:
                            ref FreqChange freqChange = ref MemoryMarshal.AsRef<FreqChange>(buffer);

                            if (ad.PlayerIdMap.TryGetValue(freqChange.PlayerId, out player))
                            {
                                _game.SetFreq(player, freqChange.NewFreq);
                            }
                            else
                            {
                                _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"FreqChange event for non-existent PlayerId {freqChange.PlayerId}.");
                            }
                            break;

                        case EventType.Kill:
                            ref Kill kill = ref MemoryMarshal.AsRef<Kill>(buffer);

                            if (!ad.PlayerIdMap.TryGetValue(kill.Killer, out Player? killer))
                            {
                                _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Kill event for non-existent killer PlayerId {kill.Killer}.");
                            }
                            else if (!ad.PlayerIdMap.TryGetValue(kill.Killed, out Player? killed))
                            {
                                _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Kill event for non-existent killed PlayerId {kill.Killed}.");
                            }
                            else
                            {
                                _game.FakeKill(killer, killed, kill.Points, kill.Flags);
                            }
                            break;

                        case EventType.Chat:
                            ref Chat chat = ref MemoryMarshal.AsRef<Chat>(buffer);

                            Span<byte> messageBytes = buffer.Slice(Chat.Length, chat.MessageLength);
                            messageBytes = StringUtils.SliceNullTerminated(messageBytes);
                            if (messageBytes.Length > ChatPacket.MaxMessageBytes - 1)
                                messageBytes = messageBytes[..(ChatPacket.MaxMessageBytes - 1)];

                            Span<char> messageChars = stackalloc char[StringUtils.DefaultEncoding.GetCharCount(messageBytes)];
                            if (StringUtils.DefaultEncoding.GetChars(messageBytes, messageChars) != messageChars.Length)
                                return;

                            if (chat.Type == ChatMessageType.Arena && ad.Settings.PlaybackArenaChat)
                            {
                                _chat.SendArenaMessage(arena, chat.Sound, messageChars);
                            }
                            else
                            {
                                if (!ad.PlayerIdMap.TryGetValue(chat.PlayerId, out player))
                                {
                                    _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Chat event for non-existent PlayerId {chat.PlayerId}.");
                                    return;
                                }

                                if ((chat.Type == ChatMessageType.Pub && ad.Settings.PlaybackPublicChat)
                                    || (chat.Type == ChatMessageType.PubMacro && ad.Settings.PlaybackPublicMacroChat)
                                    || (chat.Type == ChatMessageType.Freq && (player.Freq == arena.SpecFreq ? ad.Settings.PlaybackSpecChat : ad.Settings.PlaybackTeamChat)))
                                {
                                    short? freq = chat.Type == ChatMessageType.Freq ? player.Freq : null;

                                    HashSet<Player> players = _objectPoolManager.PlayerSetPool.Get();
                                    try
                                    {
                                        GetWatching(arena, players, freq);
                                        _chat.SendAnyMessage(players, chat.Type, chat.Sound, player, messageChars);
                                    }
                                    finally
                                    {
                                        _objectPoolManager.PlayerSetPool.Return(players);
                                    }
                                }
                            }
                            break;

                        case EventType.Position:
                            ref Position position = ref MemoryMarshal.AsRef<Position>(buffer);

                            int length = position.PositionPacket.Type;
                            short playerId = (short)(uint)position.PositionPacket.Time;
                            if (ad.PlayerIdMap.TryGetValue(playerId, out player))
                            {
                                position.PositionPacket.Type = (byte)C2SPacketType.Position;
                                position.PositionPacket.Time = now;

                                if (length == C2S_PositionPacket.Length)
                                {
                                    _game.FakePosition(player, ref position.PositionPacket);
                                }
                                else if (length == C2S_PositionPacket.LengthWithExtra)
                                {
                                    ref PositionWithExtra positionWithExtra = ref MemoryMarshal.AsRef<PositionWithExtra>(buffer);
                                    _game.FakePosition(player, ref positionWithExtra.PositionPacket, ref positionWithExtra.ExtraPositionData);
                                }
                            }
                            else
                            {
                                _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Position event for non-existent PlayerId {playerId}");
                            }
                            break;

                        case EventType.Packet:
                            ref PacketWrapper packetWrapper = ref MemoryMarshal.AsRef<PacketWrapper>(buffer);
                            break;

                        case EventType.Brick:
                            ref Brick brick = ref MemoryMarshal.AsRef<Brick>(buffer);
                            // TODO: Add a way to drop a brick with a specified (prior) time: brick.BrickData.StartTime
                            _brickManager.DropBrick(arena, brick.BrickData.Freq, brick.BrickData.X1, brick.BrickData.Y1, brick.BrickData.X2, brick.BrickData.Y2);
                            break;

                        case EventType.BallFire:
                            break;

                        case EventType.BallCatch:
                            break;

                        case EventType.BallPacket:
                            {
                                ref BallPacketWrapper ballPacketWrapper = ref MemoryMarshal.AsRef<BallPacketWrapper>(buffer);

                                if (ballPacketWrapper.BallPacket.PlayerId != -1)
                                {
                                    if (!ad.PlayerIdMap.TryGetValue(ballPacketWrapper.BallPacket.PlayerId, out player))
                                    {
                                        _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"{EventType.BallPacket} event for non-existent carrier, PlayerId {ballPacketWrapper.BallPacket.PlayerId}");
                                        return;
                                    }

                                    ballPacketWrapper.BallPacket.PlayerId = (short)player.Id;
                                }

                                HashSet<Player> players = _objectPoolManager.PlayerSetPool.Get();
                                try
                                {
                                    GetWatching(arena, players, null);
                                    _network.SendToSet(players, ref ballPacketWrapper.BallPacket, NetSendFlags.Unreliable | NetSendFlags.PriorityP4);
                                }
                                finally
                                {
                                    _objectPoolManager.PlayerSetPool.Return(players);
                                }
                                break;
                            }
                        case EventType.BallGoal:
                            break;

                        case EventType.ArenaMessage:
                            break;

                        case EventType.CrownToggleOn:
                        case EventType.CrownToggleOff:
                            {
                                bool on = head.Type == EventType.CrownToggleOn;
                                ref CrownToggle crownToggle = ref MemoryMarshal.AsRef<CrownToggle>(buffer);

                                if (ad.PlayerIdMap.TryGetValue(crownToggle.PlayerId, out player))
                                {
                                    if (head.Type == EventType.CrownToggleOn)
                                        _crowns.ToggleOn(player, TimeSpan.Zero);
                                    else
                                        _crowns.ToggleOff(player);
                                }
                                else
                                {
                                    _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"{head.Type} event for non-existent PlayerId {crownToggle.PlayerId}.");
                                }
                            }
                            break;

                        case EventType.StaticFlagFullUpdate:
                            {
                                ref StaticFlagFullUpdate fullUpdate = ref MemoryMarshal.AsRef<StaticFlagFullUpdate>(buffer);
                                short flagCount = fullUpdate.FlagCount;
                                Span<byte> flagOwnerBytes = buffer[StaticFlagFullUpdate.Length..];
                                Span<short> flagOwners = MemoryMarshal.Cast<byte, short>(flagOwnerBytes);
                                if (flagOwners.Length != flagCount)
                                {
                                    _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to playback the {EventType.StaticFlagFullUpdate} because the event's data is not the right length for the flag count it specifies.");
                                    return;
                                }

                                if (!BitConverter.IsLittleEndian)
                                {
                                    for (int i = 0; i < flagCount; i++)
                                    {
                                        flagOwners[i] = BinaryPrimitives.ReverseEndianness(flagOwners[i]);
                                    }
                                }

                                IStaticFlagGame? staticFlagGame = arena.GetInterface<IStaticFlagGame>();
                                if (staticFlagGame is not null)
                                {
                                    try
                                    {
                                        if (!staticFlagGame.SetFlagOwners(arena, flagOwners))
                                        {
                                            _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"{EventType.StaticFlagFullUpdate} event, but setting flag owners failed.");
                                        }
                                    }
                                    finally
                                    {
                                        arena.ReleaseInterface(ref staticFlagGame);
                                    }
                                }
                                else
                                {
                                    _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to playback the {EventType.StaticFlagFullUpdate} because {nameof(IStaticFlagGame)} was not found.");
                                }
                            }
                            break;

                        case EventType.StaticFlagClaimed:
                            {
                                ref StaticFlagClaimed claimed = ref MemoryMarshal.AsRef<StaticFlagClaimed>(buffer);
                                if (!ad.PlayerIdMap.TryGetValue(claimed.PlayerId, out player))
                                {
                                    _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"{head.Type} event for non-existent PlayerId {claimed.PlayerId}.");
                                    return;
                                }

                                IStaticFlagGame? staticFlagGame = arena.GetInterface<IStaticFlagGame>();
                                if (staticFlagGame is not null)
                                {
                                    try
                                    {
                                        staticFlagGame.FakeTouchFlag(player, claimed.FlagId);
                                    }
                                    finally
                                    {
                                        arena.ReleaseInterface(ref staticFlagGame);
                                    }
                                }
                                else
                                {
                                    _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"Unable to playback the {EventType.StaticFlagFullUpdate} because {nameof(IStaticFlagGame)} was not found.");
                                }
                            }
                            break;

                        case EventType.CarryFlagGameReset:
                            ref CarryFlagGameReset carryFlagGameReset = ref MemoryMarshal.AsRef<CarryFlagGameReset>(buffer);
                            S2C_FlagReset flagResetPacket = new(carryFlagGameReset.Freq, carryFlagGameReset.Points);
                            _network.SendToArena(arena, null, ref flagResetPacket, NetSendFlags.Reliable);
                            break;

                        case EventType.CarryFlagOnMap:
                            ref CarryFlagOnMap carryFlagOnMap = ref MemoryMarshal.AsRef<CarryFlagOnMap>(buffer);
                            S2C_FlagLocation flagLocationPacket = new(carryFlagOnMap.FlagId, carryFlagOnMap.X, carryFlagOnMap.Y, carryFlagOnMap.Freq);
                            _network.SendToArena(arena, null, ref flagLocationPacket, NetSendFlags.Reliable);
                            break;

                        case EventType.CarryFlagPickup:
                            ref CarryFlagPickup carryFlagPickup = ref MemoryMarshal.AsRef<CarryFlagPickup>(buffer);
                            if (ad.PlayerIdMap.TryGetValue(carryFlagPickup.PlayerId, out player))
                            {
                                S2C_FlagPickup flagPickupPacket = new(carryFlagPickup.FlagId, (short)player.Id);
                                _network.SendToArena(arena, null, ref flagPickupPacket, NetSendFlags.Reliable);
                            }
                            else
                            {
                                _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"{head.Type} event for non-existent PlayerId {carryFlagPickup.PlayerId}.");
                            }
                            break;

                        case EventType.CarryFlagDrop:
                            ref CarryFlagDrop carryFlagDrop = ref MemoryMarshal.AsRef<CarryFlagDrop>(buffer);
                            if (ad.PlayerIdMap.TryGetValue(carryFlagDrop.PlayerId, out player))
                            {
                                S2C_FlagDrop flagDropPacket = new((short)player.Id);
                                _network.SendToArena(arena, null, ref flagDropPacket, NetSendFlags.Reliable);
                            }
                            else
                            {
                                _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"{head.Type} event for non-existent PlayerId {carryFlagDrop.PlayerId}.");
                            }
                            break;

                        case EventType.SecuritySeedChange:
                            ref SecuritySeedChange securitySeedChange = ref MemoryMarshal.AsRef<SecuritySeedChange>(buffer);
                            _securitySeedSync.OverrideArenaSeedInfo(arena, securitySeedChange.GreenSeed, securitySeedChange.DoorSeed, ServerTick.Now - securitySeedChange.TimeDelta);
                            break;

                        case EventType.AttachChange:
                            ref AttachChange attachChange = ref MemoryMarshal.AsRef<AttachChange>(buffer);
                            if (!ad.PlayerIdMap.TryGetValue(attachChange.PlayerId, out player))
                            {
                                _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"{head.Type} event for non-existent PlayerId {attachChange.PlayerId}.");
                                break;
                            }

                            Player? toPlayer;
                            if (attachChange.ToPlayerId == -1)
                            {
                                toPlayer = null; // detach
                            }
                            else if (!ad.PlayerIdMap.TryGetValue(attachChange.ToPlayerId, out toPlayer))
                            {
                                _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"{head.Type} event for non-existent ToPlayerId {attachChange.ToPlayerId}.");
                                break;
                            }

                            _game.Attach(player, toPlayer);
                            break;

                        case EventType.TurretKickoff:
                            ref TurretKickoff turretKickoff = ref MemoryMarshal.AsRef<TurretKickoff>(buffer);
                            if (ad.PlayerIdMap.TryGetValue(turretKickoff.PlayerId, out player))
                            {
                                _game.TurretKickoff(player);
                            }
                            else
                            {
                                _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"{head.Type} event for non-existent PlayerId {turretKickoff.PlayerId}.");
                            }
                            break;

                        case EventType.PositionWrapper:
                            ref PositionWrapper positionWrapper = ref MemoryMarshal.AsRef<PositionWrapper>(buffer);
                            if (ad.PlayerIdMap.TryGetValue(positionWrapper.PlayerId, out player))
                            {
                                _game.FakePosition(player, ref positionWrapper.PositionPacket);
                            }
                            break;

                        case EventType.PositionWithExtraWrapper:
                            ref PositionWithExtraWrapper positionWithExtraWrapper = ref MemoryMarshal.AsRef<PositionWithExtraWrapper>(buffer);
                            if (ad.PlayerIdMap.TryGetValue(positionWithExtraWrapper.PlayerId, out player))
                            {
                                _game.FakePosition(player, ref positionWithExtraWrapper.PositionPacket, ref positionWithExtraWrapper.ExtraPositionData);
                            }
                            break;

                        case EventType.C2SLatencyEstimateChanged:
                            ref C2SLatencyEstimateChange c2sLatencyEstimateChange = ref MemoryMarshal.AsRef<C2SLatencyEstimateChange>(buffer);
                            if (ad.PlayerIdMap.TryGetValue(c2sLatencyEstimateChange.PlayerId, out player))
                            {
                                _lagCollect.SetFakeC2SMinLatencyEstimate(player, c2sLatencyEstimateChange.C2SLatencyEstimate);
                            }
                            else
                            {
                                _logManager.LogA(LogLevel.Warn, nameof(ReplayModule), arena, $"{head.Type} event for non-existent PlayerId {c2sLatencyEstimateChange.PlayerId}.");
                            }
                            break;

                        default:
                            break;
                    }
                }
                finally
                {
                    _recordBufferPool.Return(playbackBuffer.Buffer, true);
                }
            }

            static int ReadFromStream(Stream fileStream, Span<byte> remaining)
            {
                int totalRead = 0;
                int bytesRead;
                while (remaining.Length > 0 && (bytesRead = fileStream.Read(remaining)) > 0)
                {
                    totalRead += bytesRead;
                    remaining = remaining[bytesRead..];
                }

                return totalRead;
            }
        }

        private void MainloopWorkitem_EndPlayback(Arena arena)
        {
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            lock (ad.Lock)
            {
                ad.State = ReplayState.None;
                ad.FileName = null;
                ad.StartedBy = null;
                ad.PlaybackTask = null;
            }

            _balls.TrySetBallCount(arena, null);

            ICarryFlagGame? carryFlagGame = arena.GetInterface<ICarryFlagGame>();
            if (carryFlagGame is not null)
            {
                try
                {
                    // Reset the carry flag game and allow it to automatically restart.
                    carryFlagGame.ResetGame(arena, -1, 0, true);
                }
                finally
                {
                    arena.ReleaseInterface(ref carryFlagGame);
                }
            }
        }

        private void LogAndNotify(Arena arena, NotifyOption notifyOption, string message, Exception? ex = null)
        {
            Log(arena, message, ex);
            Notify(arena, notifyOption, message);
        }

        /// <summary>
        /// Logs and notifies, given who started the recording or playback (rather than reading it from the arena's data).
        /// </summary>
        private void LogAndNotify(Arena arena, NotifyOption notifyOption, string? startedBy, string message, Exception? ex = null)
        {
            Log(arena, message, ex);
            Notify(arena, notifyOption, message, startedBy);
        }

        private void Log(Arena arena, string message, Exception? ex)
        {
            StringBuilder sb = _objectPoolManager.StringBuilderPool.Get();

            try
            {
                sb.Append(message);

                if (ex is not null)
                {
                    sb.Append(' ');
                    sb.Append(ex.ToString());
                }

                _logManager.LogA(LogLevel.Info, nameof(ReplayModule), arena, sb);
            }
            finally
            {
                _objectPoolManager.StringBuilderPool.Return(sb);
            }
        }

        private void Notify(Arena arena, NotifyOption notifyOption, string message)
        {
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            Notify(arena, notifyOption, message, ad.StartedBy);
        }

        /// <summary>
        /// Notifies, given who started the recording or playback (rather than reading it from the arena's data).
        /// </summary>
        private void Notify(Arena arena, NotifyOption notifyOption, string message, string? startedBy)
        {
            if (arena is null)
                return;

            if (notifyOption == NotifyOption.Player)
            {
                if (string.IsNullOrWhiteSpace(startedBy))
                    return;

                Player? player = _playerData.FindPlayer(startedBy);
                if (player is null
                    || player.Arena != arena
                    || player.Status != PlayerState.Playing)
                {
                    return;
                }

                _chat.SendMessage(player, $"{ReplayCommandName}: {message}");
            }
            else if (notifyOption == NotifyOption.Arena)
            {
                _chat.SendArenaMessage(arena, $"{ReplayCommandName}: {message}");
            }
        }

        private void Notify(Arena arena, NotifyOption notifyOption, StringBuilder message)
        {
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            if (notifyOption == NotifyOption.Player)
            {
                if (string.IsNullOrWhiteSpace(ad.StartedBy))
                    return;

                Player? player = _playerData.FindPlayer(ad.StartedBy);
                if (player is null
                    || player.Arena != arena
                    || player.Status != PlayerState.Playing)
                {
                    return;
                }

                _chat.SendMessage(player, $"{ReplayCommandName}: {message}");
            }
            else if (notifyOption == NotifyOption.Arena)
            {
                _chat.SendArenaMessage(arena, $"{ReplayCommandName}: {message}");
            }
        }

        private void GetWatching(Arena arena, HashSet<Player> set, short? freq = null)
        {
            if (arena is null || set is null)
                return;

            _playerData.Lock();

            try
            {
                foreach (Player player in _playerData.Players)
                {
                    if (player.Status == PlayerState.Playing
                        && player.Arena == arena
                        && player.Type != ClientType.Fake
                        && (freq is null || player.Freq == freq.Value))
                    {
                        set.Add(player);
                    }
                }
            }
            finally
            {
                _playerData.Unlock();
            }
        }

        private void LockAllSpec(Arena arena)
        {
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            if (ad.IFreqManagerEnforcerAdvisorRegistrationToken is not null)
                return;

            ad.IFreqManagerEnforcerAdvisorRegistrationToken = arena.RegisterAdvisor<IFreqManagerEnforcerAdvisor>(this);

            HashSet<Player> set = _objectPoolManager.PlayerSetPool.Get();

            try
            {
                GetWatching(arena, set);

                foreach (Player player in set)
                {
                    _game.SetShipAndFreq(player, ShipType.Spec, arena.SpecFreq);
                }
            }
            finally
            {
                _objectPoolManager.PlayerSetPool.Return(set);
            }
        }

        private void UnlockAllSpec(Arena arena)
        {
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            if (ad.IFreqManagerEnforcerAdvisorRegistrationToken is not null)
            {
                arena.UnregisterAdvisor(ref ad.IFreqManagerEnforcerAdvisorRegistrationToken);
            }
        }

        #region Helper types

        private enum NotifyOption
        {
            /// <summary>
            /// No notification.
            /// </summary>
            None,

            /// <summary>
            /// The player that started the playback or recording is notified.
            /// </summary>
            Player,

            /// <summary>
            /// The arena is notified.
            /// </summary>
            Arena,

            // TODO: maybe add the ability to notify those that can use the ?replay command?
            //Staff,
        }

        /// <summary>
        /// A replay in the recordings folder, for <c>?replay list</c>.
        /// </summary>
        /// <param name="Name">The path of the replay relative to the recordings folder, which is what <c>?replay play</c> takes.</param>
        /// <param name="ArenaName">The name of the arena it was recorded in.</param>
        /// <param name="BaseName">The base name of the arena it was recorded in.</param>
        /// <param name="Recorded">When it was recorded.</param>
        /// <param name="EndTime">How long it is, in ticks (hundredths of a second).</param>
        /// <param name="Recorder">The name of the player who recorded it, if any.</param>
        private readonly record struct ReplayListEntry(string Name, string ArenaName, string BaseName, DateTimeOffset Recorded, uint EndTime, string Recorder);

        private enum PlaybackCommand
        {
            Stop,
            Pause,
            Resume,
        }

        private readonly struct RecordBuffer
        {
            public readonly byte[] Buffer;
            public readonly int Length;

            public RecordBuffer(byte[] buffer, int length)
            {
                Buffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
                Length = length;
            }
        }

        private readonly struct PlaybackBuffer
        {
            public readonly Arena Arena;
            public readonly byte[] Buffer;
            public readonly int Length;

            public PlaybackBuffer(Arena arena, byte[] buffer, int length)
            {
                Arena = arena ?? throw new ArgumentNullException(nameof(arena));
                Buffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
                Length = length;
            }
        }

        private struct Settings
        {
            public readonly NotifyOption NotifyPlayback;
            public readonly NotifyOption NotifyPlaybackError;
            public readonly NotifyOption NotifyRecording;
            public readonly NotifyOption NotifyRecordingError;

            public readonly bool PlaybackMapCheckEnabled;
            public readonly bool PlaybackSpecFreqCheckEnabled;
            public readonly bool PlaybackLockTeams;
            public readonly bool PlaybackPrintComments;

            public readonly bool RecordPublicChat;
            public readonly bool RecordPublicMacroChat;
            public readonly bool RecordSpecChat;
            public readonly bool RecordTeamChat;
            public readonly bool RecordArenaChat;

            public readonly bool PlaybackPublicChat;
            public readonly bool PlaybackPublicMacroChat;
            public readonly bool PlaybackSpecChat;
            public readonly bool PlaybackTeamChat;
            public readonly bool PlaybackArenaChat;

            private const string NotifyPlaybackHelpOptions = "None = no notifications, Player = the player that started the playback, Arena = players in the arena.";
            private const string NotifyRecordingHelpOptions = "None = no notifications, Player = the player that started the recording, Arena = players in the arena.";

            [ConfigHelp<NotifyOption>("Replay", "NotifyPlayback", ConfigScope.Arena, Default = NotifyOption.Arena,
                Description = $"Who gets notifications about playback (start, stop, pause, and resume). {NotifyPlaybackHelpOptions}")]
            [ConfigHelp<NotifyOption>("Replay", "NotifyPlaybackError", ConfigScope.Arena, Default = NotifyOption.Player,
                Description = $"Who gets notifications about playback errors. {NotifyPlaybackHelpOptions}")]
            [ConfigHelp<NotifyOption>("Replay", "NotifyRecording", ConfigScope.Arena, Default = NotifyOption.Player,
                Description = $"Who gets notifications about recording (start and stop). {NotifyRecordingHelpOptions}")]
            [ConfigHelp<NotifyOption>("Replay", "NotifyRecordingError", ConfigScope.Arena, Default = NotifyOption.Player,
                Description = $"Who gets notifications about recording errors. {NotifyRecordingHelpOptions}")]
            [ConfigHelp<bool>("Replay", "PlaybackMapCheckEnabled", ConfigScope.Arena, Default = true,
                Description = $"Whether to check if the map in the current arena matches the recording's map when starting a playback.")]
            [ConfigHelp<bool>("Replay", "PlaybackSpecFreqCheckEnabled", ConfigScope.Arena, Default = true,
                Description = $"Whether to check if the arena's spec freq matches the recording's.")]
            [ConfigHelp<bool>("Replay", "PlaybackLockTeams", ConfigScope.Arena, Default = false,
                Description = $"Whether teams are locked during a playback.")]
            [ConfigHelp<bool>("Replay", "PlaybackPrintComments", ConfigScope.Arena, Default = true,
                Description = $"Whether to print a replay's comments as arena messages at the start of a playback.")]
            [ConfigHelp<bool>("Replay", "RecordPublicChat", ConfigScope.Arena, Default = true,
                Description = $"Whether public chat messages are recorded.")]
            [ConfigHelp<bool>("Replay", "RecordPublicMacroChat", ConfigScope.Arena, Default = true,
                Description = $"Whether public macro chat messages are recorded.")]
            [ConfigHelp<bool>("Replay", "RecordSpecChat", ConfigScope.Arena, Default = true,
                Description = $"Whether spectator chat messages are recorded.")]
            [ConfigHelp<bool>("Replay", "RecordTeamChat", ConfigScope.Arena, Default = true,
                Description = $"Whether team chat messages are recorded.")]
            [ConfigHelp<bool>("Replay", "RecordArenaChat", ConfigScope.Arena, Default = true,
                Description = $"Whether arena (green) chat messages are recorded.")]
            [ConfigHelp<bool>("Replay", "PlaybackPublicChat", ConfigScope.Arena, Default = true,
                Description = $"Whether public chat messages are played back.")]
            [ConfigHelp<bool>("Replay", "PlaybackPublicMacroChat", ConfigScope.Arena, Default = true,
                Description = $"Whether public macro chat messages are played back.")]
            [ConfigHelp<bool>("Replay", "PlaybackSpecChat", ConfigScope.Arena, Default = true,
                Description = $"Whether spectator chat messages are played back.")]
            [ConfigHelp<bool>("Replay", "PlaybackTeamChat", ConfigScope.Arena, Default = true,
                Description = $"Whether team chat messages are played back.")]
            [ConfigHelp<bool>("Replay", "PlaybackArenaChat", ConfigScope.Arena, Default = true,
                Description = $"Whether arena (green) chat messages are played back.")]
            public Settings(IConfigManager configManager, ConfigHandle ch) : this()
            {
                ArgumentNullException.ThrowIfNull(configManager);
                ArgumentNullException.ThrowIfNull(ch);

                // notification settings
                NotifyPlayback = configManager.GetEnum(ch, "Replay", "NotifyPlayback", NotifyOption.Arena);
                NotifyPlaybackError = configManager.GetEnum(ch, "Replay", "NotifyPlaybackError", NotifyOption.Player);
                NotifyRecording = configManager.GetEnum(ch, "Replay", "NotifyRecording", NotifyOption.Player);
                NotifyRecordingError = configManager.GetEnum(ch, "Replay", "NotifyRecordingError", NotifyOption.Player);

                // playback settings
                PlaybackMapCheckEnabled = configManager.GetBool(ch, "Replay", "PlaybackMapCheckEnabled", ReplaySettings.PlaybackMapCheckEnabled.Default);
                PlaybackSpecFreqCheckEnabled = configManager.GetBool(ch, "Replay", "PlaybackSpecFreqCheckEnabled", ReplaySettings.PlaybackSpecFreqCheckEnabled.Default);
                PlaybackLockTeams = configManager.GetBool(ch, "Replay", "PlaybackLockTeams", ReplaySettings.PlaybackLockTeams.Default);
                PlaybackPrintComments = configManager.GetBool(ch, "Replay", "PlaybackPrintComments", ReplaySettings.PlaybackPrintComments.Default);

                // chat settings (recording)
                RecordPublicChat = configManager.GetBool(ch, "Replay", "RecordPublicChat", ReplaySettings.RecordPublicChat.Default);
                RecordPublicMacroChat = configManager.GetBool(ch, "Replay", "RecordPublicMacroChat", ReplaySettings.RecordPublicMacroChat.Default);
                RecordSpecChat = configManager.GetBool(ch, "Replay", "RecordSpecChat", ReplaySettings.RecordSpecChat.Default);
                RecordTeamChat = configManager.GetBool(ch, "Replay", "RecordTeamChat", ReplaySettings.RecordTeamChat.Default);
                RecordArenaChat = configManager.GetBool(ch, "Replay", "RecordArenaChat", ReplaySettings.RecordArenaChat.Default);

                // chat settings (playback)
                PlaybackPublicChat = configManager.GetBool(ch, "Replay", "PlaybackPublicChat", ReplaySettings.PlaybackPublicChat.Default);
                PlaybackPublicMacroChat = configManager.GetBool(ch, "Replay", "PlaybackPublicMacroChat", ReplaySettings.PlaybackPublicMacroChat.Default);
                PlaybackSpecChat = configManager.GetBool(ch, "Replay", "PlaybackSpecChat", ReplaySettings.PlaybackSpecChat.Default);
                PlaybackTeamChat = configManager.GetBool(ch, "Replay", "PlaybackTeamChat", ReplaySettings.PlaybackTeamChat.Default);
                PlaybackArenaChat = configManager.GetBool(ch, "Replay", "PlaybackArenaChat", ReplaySettings.PlaybackArenaChat.Default);
            }
        }

        private sealed class ArenaData : IResettable, IDisposable
        {
            public Settings Settings;

            /// <summary>
            /// Advisor for locking players to spectator mode during a playback.
            /// </summary>
            public AdvisorRegistrationToken<IFreqManagerEnforcerAdvisor>? IFreqManagerEnforcerAdvisorRegistrationToken;

            /// <summary>
            /// The current state.
            /// </summary>
            public ReplayState State;

            /// <summary>
            /// The name of the file being recorded or played.
            /// </summary>
            /// <remarks>
            /// This will be <see langword="null"/> until the the file is actually opened by the worker thread.
            /// </remarks>
            public string? FileName;

            /// <summary>
            /// The name of the player that started the recording or playback.
            /// </summary>
            public string? StartedBy;

            /// <summary>
            /// The current position of a playback (for showing the percentage).
            /// </summary>
            public double PlaybackPosition;

            /// <summary>
            /// Whether the playback is currently paused.
            /// </summary>
            public bool IsPlaybackPaused;

            /// <summary>
            /// The task for recording.
            /// </summary>
            public Task? RecorderTask;

            /// <summary>
            /// The task for playback.
            /// </summary>
            public Task? PlaybackTask;

            /// <summary>
            /// For playback, maps playerIds in a replay to the fake players.
            /// </summary>
            public readonly Dictionary<short, Player> PlayerIdMap = [];

            /// <summary>
            /// Queue for commands to the thread performing a playback.
            /// </summary>
            public readonly BlockingCollection<PlaybackCommand> PlaybackQueue = [];

            /// <summary>
            /// Queue of events to record.
            /// </summary>
            /// <remarks>
            /// Thread synchronization might seem strange for this field. However, here is the gist.
            /// The mainloop thread: 
            /// - is responsible for constructing the queue, 
            /// - is the sole producer (all events written to the queue are on the mainloop thread, this includes callbacks and packet handlers), 
            /// - is the one that will mark the queue complete for adding
            /// - and is the one that will dispose of the queue and the reference to it.
            /// The <see cref="RecorderTask"/> is the sole consumer.
            /// </remarks>
            public BlockingCollection<RecordBuffer>? RecorderQueue;

            /// <summary>
            /// For thread synchronization.
            /// </summary>
            public readonly Lock Lock = new();

            // Cached delegate
            public readonly Func<bool> HasPlaybackCommandFunc;

            public ArenaData()
            {
                HasPlaybackCommandFunc = HasPlaybackCommand;
            }

            private bool HasPlaybackCommand()
            {
                return PlaybackQueue.Count > 0;
            }

            public bool TryReset()
            {
                lock (Lock)
                {
                    Settings = default;
                    IFreqManagerEnforcerAdvisorRegistrationToken = null;
                    State = ReplayState.None;
                    FileName = null;
                    StartedBy = null;
                    PlaybackPosition = 0;
                    IsPlaybackPaused = false;
                    RecorderTask = null;
                    PlaybackTask = null;
                    PlayerIdMap.Clear();

                    while (PlaybackQueue.TryTake(out _)) { }

                    RecorderQueue = null;
                }

                return true;
            }

            #region IDisposable

            private bool isDisposed;

            private void Dispose(bool disposing)
            {
                if (!isDisposed)
                {
                    if (disposing)
                    {
                        PlaybackQueue?.Dispose();
                        RecorderQueue?.Dispose();
                    }

                    isDisposed = true;
                }
            }

            void IDisposable.Dispose()
            {
                Dispose(disposing: true);
                GC.SuppressFinalize(this);
            }

            #endregion
        }

        #endregion
    }
}
