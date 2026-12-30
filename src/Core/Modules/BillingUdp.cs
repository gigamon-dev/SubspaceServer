using Microsoft.Extensions.ObjectPool;
using SS.Core.ComponentAdvisors;
using SS.Core.ComponentCallbacks;
using SS.Core.ComponentInterfaces;
using SS.Packets;
using SS.Packets.Billing;
using SS.Packets.Game;
using SS.Utilities;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using BillingSettings = SS.Core.ConfigHelp.Constants.Global.Billing;

namespace SS.Core.Modules
{
    /// <summary>
    /// Module for connecting to a billing server via the UDP billing protocol.
    /// </summary>
    /// <remarks>
    /// <para>
    /// To use this module the <see cref="EncryptionVIE"/> module must be loaded first.
    /// </para>
    /// <para>
    /// This module is the equivalent of the 'billing_ssc' module in ASSS.
    /// </para>
    /// </remarks>
    [CoreModuleInfo]
    public sealed class BillingUdp : IModule, IModuleLoaderAware, IBilling, IAuth, IClientConnectionHandler, IChatAdvisor, IFreqManagerEnforcerAdvisor, IDisposable
    {
        // required dependencies
        private readonly IComponentBroker _broker;
        private readonly ICapabilityManager _capabilityManager;
        private readonly IChat _chat;
        private readonly ICommandManager _commandManager;
        private readonly IConfigManager _configManager;
        private readonly ILogManager _logManager;
        private readonly IMainloop _mainloop;
        private readonly IMainloopTimer _mainloopTimer;
        private readonly INetwork _network;
        private readonly INetworkClient _networkClient;
        private readonly IObjectPoolManager _objectPoolManager;
        private readonly IPlayerData _playerData;

        // optional dependencies
        private IArenaPlayerStats? _arenaPlayerStats;
        private IBillingFallback? _billingFallback;

        private InterfaceRegistrationToken<IAuth>? _iAuthToken;
        private InterfaceRegistrationToken<IBilling>? _iBillingToken;

        // Registered on the root broker rather than per arena: a restriction the billing server sets
        // follows the player around the zone, and must not be something an arena can opt out of.
        private AdvisorRegistrationToken<IChatAdvisor>? _iChatAdvisorToken;
        private AdvisorRegistrationToken<IFreqManagerEnforcerAdvisor>? _iFreqManagerEnforcerAdvisorToken;

        private PlayerDataKey<PlayerData> _pdKey;

        // Config settings
        private bool _cfgLoadPublicPlayerScores;
        private bool _cfgSavePublicPlayerScores;
        private TimeSpan _cfgRetryTimeSpan;
        private int _cfgMaxConcurrentBannerUpload;
        private bool _cfgEnableIsometryCompatibility;
        private bool _cfgSessionReattach;
        private bool _cfgRelayChatPackets;
        private bool _cfgKickUnauthenticatedOnReconnect;

        private int _pendingAuths;
        private int _interruptedAuths;
        private DateTime? _interruptedAuthsDampTime;
        private BillingState _state = BillingState.NoSocket;
        private IClientConnection? _cc;
        private readonly AutoResetEvent _disconnectedAutoResetEvent = new(false);
        private DateTime _lastEvent;
        private byte[]? _identity = null;
        private int _identityLength = 0;
        private readonly Dictionary<int, S2B_UserBanner> _bannerUploadDictionary = new(32);
        private int _bannerUploadPendingCount = 0;
        private readonly Lock _lock = new();

        /// <summary>
        /// Players by the connection ID that the billing server knows them by.
        /// </summary>
        /// <remarks>
        /// Each login sent to the billing server is given a new connection ID, rather than using the player's PlayerId.
        /// PlayerIds are reused, so with a slow enough billing server, a response meant for a player that has left
        /// could otherwise be applied to a new player that was given the same PlayerId.
        /// Synchronized with <see cref="_lock"/>.
        /// </remarks>
        private readonly Dictionary<int, Player> _connectionIdToPlayer = new(Constants.TargetPlayerCount);

        /// <summary>
        /// The next connection ID to give out. Synchronized with <see cref="_lock"/>.
        /// </summary>
        private int _nextConnectionId = 0;

        // Session reattach
        private ReattachPhase _reattachPhase = ReattachPhase.None;
        private BillingSessionReattachRun? _reattachRun;
        private DateTime _serverConnectTime;
        private readonly List<BillingSessionReattachResult> _reattachResults = [];

        /// <summary>
        /// How long after connecting to wait for the billing server to say that it supports session reattach.
        /// </summary>
        private static readonly TimeSpan ReattachCapabilitiesTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// How long to wait for the billing server to answer one session reattach packet.
        /// </summary>
        private static readonly TimeSpan ReattachPacketTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// How long before the billing server stops accepting session reattach packets to stop sending
        /// them, leaving time for the packet that ends it to arrive.
        /// </summary>
        private static readonly TimeSpan ReattachStopMargin = TimeSpan.FromSeconds(5);

        // Cached delegates
        private readonly ClientReliableCallback _mainloop_ReliableCallback_ServerDisconnect;
        private readonly ClientReliableCallback _mainloop_ReliableCallback_BannerComplete;
        private readonly BillingFallbackDoneDelegate<Player> _fallbackDone;

        public BillingUdp(
            IComponentBroker broker,
            ICapabilityManager capabilityManager,
            IChat chat,
            ICommandManager commandManager,
            IConfigManager configManager,
            ILogManager logManager,
            IMainloop mainloop,
            IMainloopTimer mainloopTimer,
            INetwork network,
            INetworkClient networkClient,
            IObjectPoolManager objectPoolManager,
            IPlayerData playerData)
        {
            _broker = broker;
            _capabilityManager = capabilityManager ?? throw new ArgumentNullException(nameof(capabilityManager));
            _chat = chat ?? throw new ArgumentNullException(nameof(chat));
            _commandManager = commandManager ?? throw new ArgumentNullException(nameof(commandManager));
            _configManager = configManager ?? throw new ArgumentNullException(nameof(configManager));
            _logManager = logManager ?? throw new ArgumentNullException(nameof(logManager));
            _mainloop = mainloop ?? throw new ArgumentNullException(nameof(mainloop));
            _mainloopTimer = mainloopTimer ?? throw new ArgumentNullException(nameof(mainloopTimer));
            _network = network ?? throw new ArgumentNullException(nameof(network));
            _networkClient = networkClient ?? throw new ArgumentNullException(nameof(networkClient));
            _objectPoolManager = objectPoolManager ?? throw new ArgumentNullException(nameof(objectPoolManager));
            _playerData = playerData ?? throw new ArgumentNullException(nameof(playerData));

            _mainloop_ReliableCallback_ServerDisconnect = Mainloop_ReliableCallback_ServerDisconnect;
            _mainloop_ReliableCallback_BannerComplete = Mainloop_ReliableCallback_BannerComplete;
            _fallbackDone = FallbackDone;
        }

        #region Module methods

        [ConfigHelp<int>("Billing", "RetryInterval", ConfigScope.Global, Default = 180,
            Description = "How many seconds to wait between tries to connect to the user database server.")]
        [ConfigHelp<bool>("Billing", "LoadPublicPlayerScores", ConfigScope.Global, Default = false,
            Description = "Whether player scores (for the public arena) should be loaded from the biller. Not recommended, so off by default.")]
        [ConfigHelp<bool>("Billing", "SavePublicPlayerScores", ConfigScope.Global, Default = true,
            Description = "Whether player scores (for the public arena) should be saved to the biller.")]
        [ConfigHelp<int>("Billing", "MaxConcurrentBannerUpload", ConfigScope.Global, Default = 1,
            Description = "The maximum # of banners to upload concurrently.")]
        [ConfigHelp<bool>("Billing", "EnableIsometryCompatibility", ConfigScope.Global, Default = false,
            Description = """
                Toggles using logic specific to the Isometry billing server.
                This should only be enabled when connecting to an Isometry 2.0+ billing server.
                """)]
        [ConfigHelp<bool>("Billing", "SessionReattach", ConfigScope.Global, Default = true,
            Description = """
                Whether to ask the billing server to give players their sessions back when the connection to it
                is restored after being lost, so that they do not have to log in again.
                This only has an effect with a billing server that supports it.
                """)]
        [ConfigHelp<bool>("Billing", "KickUnauthenticatedOnReconnect", ConfigScope.Global, Default = false,
            Description = """
                Whether to kick the players who were let in without being authenticated, with a ^ in front of their name,
                once the connection to the billing server is restored. They were let in because there was no connection
                to check them with, and are not necessarily who their name says. Kicking them has them log in again properly.
                """)]
        [ConfigHelp<bool>("Billing", "RelayChatPackets", ConfigScope.Global, Default = true,
            Description = """
                Whether to pass a chat packet the billing server sends a player (wrapped in a user packet) on to that
                player as it is, whatever its chat type, so the billing server can send, for example, a red warning.
                The zone tells the billing server it does this; one that does not know about it never sends one.
                """)]
        bool IModule.Load(IComponentBroker broker)
        {
            _arenaPlayerStats = broker.GetInterface<IArenaPlayerStats>();
            _billingFallback = broker.GetInterface<IBillingFallback>();

            _pdKey = _playerData.AllocatePlayerData<PlayerData>();

            _network.AddPacket(C2SPacketType.RegData, Packet_RegData);

            _cfgLoadPublicPlayerScores = _configManager.GetBool(_configManager.Global, "Billing", "LoadPublicPlayerScores", BillingSettings.LoadPublicPlayerScores.Default);
            _cfgSavePublicPlayerScores = _configManager.GetBool(_configManager.Global, "Billing", "SavePublicPlayerScores", BillingSettings.SavePublicPlayerScores.Default);
            _cfgRetryTimeSpan = TimeSpan.FromSeconds(_configManager.GetInt(_configManager.Global, "Billing", "RetryInterval", BillingSettings.RetryInterval.Default));
            _cfgMaxConcurrentBannerUpload = _configManager.GetInt(_configManager.Global, "Billing", "MaxConcurrentBannerUpload", BillingSettings.MaxConcurrentBannerUpload.Default);
            _cfgEnableIsometryCompatibility = _configManager.GetBool(_configManager.Global, "Billing", "EnableIsometryCompatibility", BillingSettings.EnableIsometryCompatibility.Default);
            _cfgSessionReattach = _configManager.GetBool(_configManager.Global, "Billing", "SessionReattach", BillingSettings.SessionReattach.Default);
            _cfgKickUnauthenticatedOnReconnect = _configManager.GetBool(_configManager.Global, "Billing", "KickUnauthenticatedOnReconnect", BillingSettings.KickUnauthenticatedOnReconnect.Default);
            _cfgRelayChatPackets = _configManager.GetBool(_configManager.Global, "Billing", "RelayChatPackets", BillingSettings.RelayChatPackets.Default);

            NewPlayerCallback.Register(broker, Callback_NewPlayer);
            PlayerActionCallback.Register(broker, Callback_PlayerAction);
            ChatMessageCallback.Register(broker, Callback_ChatMessage);
            BannerSetCallback.Register(broker, Callback_BannerSet);

            _commandManager.AddCommand("usage", Command_usage);
            _commandManager.AddCommand("userid", Command_userid);
            _commandManager.AddCommand("userdbadm", Command_userdbadm);
            _commandManager.DefaultCommandReceived += DefaultCommandReceived;

            _iAuthToken = broker.RegisterInterface<IAuth>(this);
            _iBillingToken = broker.RegisterInterface<IBilling>(this);

            _iChatAdvisorToken = broker.RegisterAdvisor<IChatAdvisor>(this);
            _iFreqManagerEnforcerAdvisorToken = broker.RegisterAdvisor<IFreqManagerEnforcerAdvisor>(this);

            return true;
        }

        void IModuleLoaderAware.PostLoad(IComponentBroker broker)
        {
            _pendingAuths = _interruptedAuths = 0;
            _mainloopTimer.SetTimer(MainloopTimer_DoWork, 100, 100, null);
        }

        void IModuleLoaderAware.PreUnload(IComponentBroker broker)
        {
            _mainloopTimer.ClearTimer(MainloopTimer_DoWork, null);

            // The following disconnect logic is in PreUnload because we want to gracefully disconnect.
            // The Network module forcefully disconnects all connections when it PreUnloads.
            // So, by the time the Unload method is called, the connection would already have been forcefully disconnected.
            // Since this module is loaded after the Network module, it is guaranteed to PreUnload before the Network module,
            // allowing us to disconnect in the nicest possible manner.

            // Drop the connection.
            lock (_lock)
            {
                if (_state != BillingState.Disabled)
                {
                    DropConnection(BillingState.Disabled);
                }

                if (_cc is not null)
                {
                    _logManager.LogM(LogLevel.Info, nameof(BillingUdp), "Waiting for the client connection to disconnect.");
                }
            }

            // Wait for the connection to disconnect.
            while (true)
            {
                lock (_lock)
                {
                    if (_cc is null)
                        break;
                }

                _disconnectedAutoResetEvent.WaitOne(10);
                _mainloop.WaitForMainWorkItemDrain();
            }
        }

        bool IModule.Unload(IComponentBroker broker)
        {
            if (!broker.UnregisterAdvisor(ref _iFreqManagerEnforcerAdvisorToken))
                return false;

            if (!broker.UnregisterAdvisor(ref _iChatAdvisorToken))
                return false;

            if (broker.UnregisterInterface(ref _iBillingToken) != 0)
                return false;

            if (broker.UnregisterInterface(ref _iAuthToken) != 0)
                return false;

            _commandManager.RemoveCommand("usage", Command_usage);
            _commandManager.RemoveCommand("userid", Command_userid);
            _commandManager.RemoveCommand("userdbadm", Command_userdbadm);
            _commandManager.DefaultCommandReceived -= DefaultCommandReceived;

            NewPlayerCallback.Unregister(broker, Callback_NewPlayer);
            PlayerActionCallback.Unregister(broker, Callback_PlayerAction);
            ChatMessageCallback.Unregister(broker, Callback_ChatMessage);
            BannerSetCallback.Unregister(broker, Callback_BannerSet);

            _network.RemovePacket(C2SPacketType.RegData, Packet_RegData);

            _playerData.FreePlayerData(ref _pdKey);

            if (_arenaPlayerStats is not null)
                broker.ReleaseInterface(ref _arenaPlayerStats);

            if (_billingFallback is not null)
                broker.ReleaseInterface(ref _billingFallback);

            return true;
        }

        #endregion

        #region IBilling

        BillingStatus IBilling.GetStatus()
        {
            lock (_lock)
            {
                return _state switch
                {
                    BillingState.NoSocket => BillingStatus.Down,
                    BillingState.Connecting => BillingStatus.Down,
                    BillingState.WaitLogin => BillingStatus.Down,
                    BillingState.LoggedIn => BillingStatus.Up,
                    BillingState.Retry => BillingStatus.Down,
                    BillingState.LoginFailed => BillingStatus.Disabled,
                    BillingState.Disabled => BillingStatus.Disabled,
                    _ => BillingStatus.Disabled,
                };
            }
        }

        bool IBilling.TryGetIdentity(Span<byte> buffer, out int bytesWritten)
        {
            lock (_lock)
            {
                if (_state == BillingState.LoggedIn
                    && _identityLength > 0
                    && _identityLength <= buffer.Length)
                {
                    new ReadOnlySpan<byte>(_identity, 0, _identityLength).CopyTo(buffer);
                    bytesWritten = _identityLength;
                    return true;
                }
                else
                {
                    bytesWritten = 0;
                    return false;
                }
            }
        }

        bool IBilling.TryGetUserId(Player player, out uint userId)
        {
            if (player is not null && player.TryGetExtraData(_pdKey, out PlayerData? playerData))
            {
                lock (_lock)
                {
                    if (playerData.IsKnownToBiller)
                    {
                        userId = playerData.BillingUserId;
                        return true;
                    }
                }
            }

            userId = default;
            return false;
        }

        bool IBilling.TryGetUsage(Player player, out TimeSpan usage, out DateTime? firstLoginTimestamp)
        {
            if (player is not null && player.TryGetExtraData(_pdKey, out PlayerData? playerData))
            {
                lock (_lock)
                {
                    if (playerData.IsKnownToBiller)
                    {
                        usage = playerData.Usage;
                        firstLoginTimestamp = playerData.FirstLogin;
                        return true;
                    }
                }
            }

            usage = default;
            firstLoginTimestamp = default;
            return false;
        }

        #endregion

        #region IAuth

        void IAuth.Authenticate(IAuthRequest authRequest)
        {
            if (authRequest is null)
                return;

            Player? player = authRequest.Player;
            if (player is null
                || !player.TryGetExtraData(_pdKey, out PlayerData? playerData)
                || authRequest.LoginBytes.Length < LoginPacket.VIELength)
            {
                authRequest.Result.Code = AuthCode.CustomText;
                authRequest.Result.SetCustomText("Internal server error.");
                return;
            }

            ref readonly LoginPacket loginPacket = ref authRequest.LoginPacket;

            lock (_lock)
            {
                // default to false
                playerData.IsKnownToBiller = false;

                // hold onto the state so that we can use it when authentication is complete
                playerData.AuthRequest = authRequest;

                if (_state == BillingState.LoggedIn)
                {
                    if (_pendingAuths < 15 && _interruptedAuths < 20)
                    {
                        uint ipAddress = 0;
                        Span<byte> ipBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref ipAddress, 1));
                        if (!player.IPAddress!.TryWriteBytes(ipBytes, out int bytesWritten))
                        {
                            FallbackDone(player, BillingFallbackResult.NotFound);
                            return;
                        }

                        ReadOnlySpan<byte> extraBytes = authRequest.ExtraBytes;
                        Span<byte> packetBytes = stackalloc byte[S2B_UserLogin.Length + S2B_UserLogin_ClientExtraData.Length];
                        ref S2B_UserLogin packet = ref MemoryMarshal.AsRef<S2B_UserLogin>(packetBytes);
                        packet = new(
                            loginPacket.Flags,
                            ipAddress,
                            loginPacket.Name,
                            loginPacket.Password,
                            AssignConnectionId(player, playerData),
                            loginPacket.MacId,
                            loginPacket.TimeZoneBias,
                            loginPacket.CVersion);

                        if (!extraBytes.IsEmpty)
                        {
                            // There is extra data at the end of the login packet.
                            // For Continuum, it's the ContId field of the login packet.
                            if (extraBytes.Length > S2B_UserLogin_ClientExtraData.Length)
                            {
                                extraBytes = extraBytes[..S2B_UserLogin_ClientExtraData.Length];
                            }

                            ref S2B_UserLogin_ClientExtraData clientExtraData = ref MemoryMarshal.AsRef<S2B_UserLogin_ClientExtraData>(packetBytes[S2B_UserLogin.Length..]);
                            extraBytes.CopyTo(clientExtraData);
                        }

                        _networkClient.SendPacket(_cc!, packetBytes[..(S2B_UserLogin.Length + extraBytes.Length)], NetSendFlags.Reliable);
                        playerData.IsKnownToBiller = true;
                        _pendingAuths++;
                    }
                    else
                    {
                        // Tell the user to try again later.                    
                        authRequest.Result.Code = AuthCode.ServerBusy;
                        authRequest.Result.Authenticated = false;
                        authRequest.Done();

                        playerData.AuthRequest = null;
                        _logManager.LogP(LogLevel.Info, nameof(BillingUdp), player, "Too many pending auths, try again later.");
                    }
                }
                else
                {
                    // Biller isn't connected, use fallback.
                    AuthenticateWithFallback(player, authRequest);
                }
            }
        }

        /// <summary>
        /// Authenticates a player without the billing server.
        /// </summary>
        /// <remarks>
        /// The <see cref="_lock"/> must be held, and <see cref="PlayerData.AuthRequest"/> must already be set to <paramref name="authRequest"/>.
        /// </remarks>
        private void AuthenticateWithFallback(Player player, IAuthRequest authRequest)
        {
            if (_billingFallback is null)
            {
                // act like not found in fallback
                FallbackDone(player, BillingFallbackResult.NotFound);
                return;
            }

            ref readonly LoginPacket loginPacket = ref authRequest.LoginPacket;

            ReadOnlySpan<byte> nameBytes = ((ReadOnlySpan<byte>)loginPacket.Name).SliceNullTerminated();
            Span<char> nameSpan = stackalloc char[StringUtils.DefaultEncoding.GetCharCount(nameBytes)];
            int decodedCharCount = StringUtils.DefaultEncoding.GetChars(nameBytes, nameSpan);
            Debug.Assert(nameSpan.Length == decodedCharCount);

            ReadOnlySpan<byte> passwordBytes = ((ReadOnlySpan<byte>)loginPacket.Password).SliceNullTerminated();
            Span<char> passwordSpan = stackalloc char[StringUtils.DefaultEncoding.GetCharCount(passwordBytes)];
            decodedCharCount = StringUtils.DefaultEncoding.GetChars(passwordBytes, passwordSpan);
            Debug.Assert(passwordSpan.Length == decodedCharCount);

            try
            {
                _billingFallback.Check(player, nameSpan, passwordSpan, _fallbackDone, player);
            }
            finally
            {
                passwordSpan.Clear();
            }
        }

        #endregion

        #region IClientConnectionHandler

        [ConfigHelp("Billing", "ServerName", ConfigScope.Global, Description = "The server name to send to the user database server.")]
        [ConfigHelp("Billing", "Password", ConfigScope.Global, Description = "The password to log in to the user database server with.")]
        [ConfigHelp<int>("Billing", "ServerID", ConfigScope.Global, Default = 0, Description = "ServerID identifying zone to user database server.")]
        [ConfigHelp<int>("Billing", "GroupID", ConfigScope.Global, Default = 1, Description = "GroupID identifying zone to user database server.")]
        [ConfigHelp<int>("Billing", "ScoreID", ConfigScope.Global, Default = 0, Description = "Server realm.")]
        void IClientConnectionHandler.Connected()
        {
            ushort port;
            if (_network.TryGetListenData(0, out IPEndPoint? endPoint, out _))
                port = (ushort)endPoint.Port;
            else
                port = 0;

            S2B_ServerConnect packet = new(
                (uint)_configManager.GetInt(_configManager.Global, "Billing", "ServerID", BillingSettings.ServerID.Default),
                (uint)_configManager.GetInt(_configManager.Global, "Billing", "GroupID", BillingSettings.GroupID.Default),
                (uint)_configManager.GetInt(_configManager.Global, "Billing", "ScoreID", BillingSettings.ScoreID.Default),
                _configManager.GetStr(_configManager.Global, "Billing", "ServerName"),
                port,
                _configManager.GetStr(_configManager.Global, "Billing", "Password"));

            lock (_lock)
            {
                _networkClient.SendPacket(_cc!, ref packet, NetSendFlags.Reliable);

                // Sent straight away rather than once logged in. A billing server that supports session
                // reattach only keeps the sessions of players who log in after it has been told that the
                // zone does too, and it is the reply to this that says whether it does.
                S2B_ServerCapabilities capabilities = new(multiCastChat: true, supportDemographics: true, supportsBanEnforcement: true, supportsSessionReattach: _cfgSessionReattach,
                                                          supportsUserPacketChat: _cfgRelayChatPackets);
                _networkClient.SendPacket(_cc!, ref capabilities, NetSendFlags.Reliable);

                _state = BillingState.WaitLogin;
                _lastEvent = _serverConnectTime = DateTime.UtcNow;
                _reattachPhase = _cfgSessionReattach ? ReattachPhase.AwaitingCapabilities : ReattachPhase.None;
            }
        }

        void IClientConnectionHandler.HandlePacket(Span<byte> data, NetReceiveFlags flags)
        {
            if (data.Length < 1)
                return;

            lock (_lock)
            {
                // Move past WaitLogin on any packet.
                if (_state == BillingState.WaitLogin)
                    LoggedIn();

                switch ((B2SPacketType)data[0])
                {
                    case B2SPacketType.UserLogin:
                        ProcessUserLogin(data);
                        break;

                    case B2SPacketType.ServerShutdown:
                        ProcessServerShutdownOrRecycle(ExitCode.None, flags);
                        break;

                    case B2SPacketType.UserPrivateChat:
                        ProcessUserPrivateChat(data);
                        break;

                    case B2SPacketType.ServerRecycle:
                        ProcessServerShutdownOrRecycle(ExitCode.Recycle, flags);
                        break;

                    case B2SPacketType.UserKickout:
                        ProcessUserKickout(data);
                        break;

                    case B2SPacketType.UserCommandChat:
                        ProcessUserCommandChat(data);
                        break;

                    case B2SPacketType.UserChannelChat:
                        ProcessUserChannelChat(data);
                        break;

                    case B2SPacketType.PlayerRestrictions:
                        ProcessPlayerRestrictions(data);
                        break;

                    case B2SPacketType.ScoreReset:
                        ProcessScoreReset(data);
                        break;

                    case B2SPacketType.UserPacket:
                        ProcessUserPacket(data);
                        break;

                    case B2SPacketType.BillingIdentity:
                        ProcessBillingIdentity(data);
                        break;

                    case B2SPacketType.UserMulticastChannelChat:
                        ProcessUserMulticastChannelChat(data);
                        break;

                    case B2SPacketType.BillerCapabilities:
                        ProcessBillerCapabilities(data);
                        break;

                    case B2SPacketType.SessionReattachResponse:
                        ProcessSessionReattachResponse(data);
                        break;

                    default:
                        _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Unsupported packet type {data[0]}.");
                        break;
                }
            }
        }

        void IClientConnectionHandler.Disconnected()
        {
            lock (_lock)
            {
                _cc = null;
                _disconnectedAutoResetEvent.Set();

                if (_state != BillingState.Disabled)
                {
                    DropConnection(BillingState.Retry);
                }
            }
        }

        #endregion

        #region IChatAdvisor

        bool IChatAdvisor.CanSendMessage(Player player, ChatMessageType messageType, StringBuilder? errorMessage)
        {
            switch (messageType)
            {
                case ChatMessageType.Pub:
                case ChatMessageType.PubMacro:
                    if (IsRestricted(player, BillingRestrictions.SilencePublic))
                    {
                        errorMessage?.Append("You are silenced and cannot send public messages.");
                        return false;
                    }
                    break;

                case ChatMessageType.Freq:
                case ChatMessageType.EnemyFreq:
                    if (IsRestricted(player, BillingRestrictions.SilenceTeam))
                    {
                        errorMessage?.Append("You are silenced and cannot send team messages.");
                        return false;
                    }
                    break;

                case ChatMessageType.Private:
                    // Only messages to players in this zone. A private message to another zone goes
                    // through the billing server, which silences those itself.
                    if (IsRestricted(player, BillingRestrictions.SilencePrivate))
                    {
                        errorMessage?.Append("You are silenced and cannot send private messages.");
                        return false;
                    }
                    break;
            }

            return true;
        }

        #endregion

        #region IFreqManagerEnforcerAdvisor

        bool IFreqManagerEnforcerAdvisor.CanEnterGame(Player player, StringBuilder? errorMessage)
        {
            BillingRestrictions restrictions = GetRestrictions(player) & ShipLockRestrictions;
            if (restrictions == BillingRestrictions.None)
                return true;

            errorMessage?.Append(GetShipLockMessage(restrictions));
            return false;
        }

        ShipMask IFreqManagerEnforcerAdvisor.GetAllowableShips(Player player, ShipType ship, short freq, StringBuilder? errorMessage)
        {
            // CanEnterGame is only asked about a player who is in spec, so this is what covers one who
            // is already flying and asks for a different ship.
            BillingRestrictions restrictions = GetRestrictions(player) & ShipLockRestrictions;
            if (restrictions == BillingRestrictions.None)
                return ShipMask.All;

            errorMessage?.Append(GetShipLockMessage(restrictions));
            return ShipMask.None;
        }

        #endregion

        /// <summary>
        /// The restrictions that keep a player out of a ship.
        /// </summary>
        private const BillingRestrictions ShipLockRestrictions =
            BillingRestrictions.SpecLock | BillingRestrictions.RegistrationLock | BillingRestrictions.NameQuotaLock;

        /// <summary>
        /// Gets the message explaining why a player may not enter a ship.
        /// </summary>
        /// <param name="restrictions">The ship-locking restrictions on the player. Must not be <see cref="BillingRestrictions.None"/>.</param>
        private static string GetShipLockMessage(BillingRestrictions restrictions)
        {
            // Most restrictive first, because naming a lesser lock while a greater one is set would tell
            // the player that clearing it would let them play. A ban they cannot resolve at all; a name
            // quota they resolve on another name; a registration they resolve here and now.
            //
            // These say what is wrong but deliberately not how to fix it. How a player registers, or
            // frees up a name, is the billing server's business and differs between them, and it sends
            // its own instructions over the command-message path. A command name hardcoded here would be
            // wrong for every billing server that does not happen to use it.
            if ((restrictions & BillingRestrictions.SpecLock) != 0)
                return "You are banned from entering a ship.";

            if ((restrictions & BillingRestrictions.NameQuotaLock) != 0)
                return "Your account has too many names. Release one to play on this one.";

            return "You must complete registration before you can play.";
        }

        /// <summary>
        /// Gets the restrictions the billing server has placed on a player.
        /// </summary>
        /// <remarks>
        /// Called from an arena's thread as well as the mainloop, since a ship change can be handled on
        /// either. <see cref="PlayerData.Restrictions"/> is what makes that safe.
        /// </remarks>
        private BillingRestrictions GetRestrictions(Player player)
        {
            if (player is null || !player.TryGetExtraData(_pdKey, out PlayerData? playerData))
                return BillingRestrictions.None;

            return playerData.Restrictions;
        }

        /// <summary>
        /// Checks whether the billing server has placed a restriction on a player.
        /// </summary>
        private bool IsRestricted(Player player, BillingRestrictions restriction)
        {
            return (GetRestrictions(player) & restriction) != 0;
        }

        #region IDisposable

        void IDisposable.Dispose()
        {
            _disconnectedAutoResetEvent.Dispose();
        }

        #endregion

        private void Packet_RegData(Player player, ReadOnlySpan<byte> data, NetReceiveFlags flags)
        {
            if (player is null || !player.TryGetExtraData(_pdKey, out PlayerData? playerData))
                return;

            if (data.Length < 1 || data.Length - 1 > S2B_UserDemographics.DataInlineArray.Length)
            {
                _logManager.LogP(LogLevel.Malicious, nameof(BillingUdp), player, $"Invalid demographics packet (length={data.Length}).");
                return;
            }

            lock (_lock)
            {
                if (playerData.HasDemographics)
                {
                    _logManager.LogP(LogLevel.Malicious, nameof(BillingUdp), player, "Duplicate demographics packet.");
                    return;
                }

                if (playerData.IsKnownToBiller && playerData.ConnectionId is int connectionId)
                {
                    Span<byte> packetBytes = stackalloc byte[S2B_UserDemographics.Length];
                    ref S2B_UserDemographics packet = ref MemoryMarshal.AsRef<S2B_UserDemographics>(packetBytes);
                    packet = new(connectionId);
                    int packetLength = packet.SetData(data[1..]);
                    _networkClient.SendPacket(_cc!, packetBytes[..packetLength], NetSendFlags.Reliable);

                    playerData.HasDemographics = true;
                }
            }
        }

        [ConfigHelp("Billing", "IP", ConfigScope.Global,
            Description = "The IP address of the user database server (no DNS hostnames allowed).")]
        [ConfigHelp<int>("Billing", "Port", ConfigScope.Global, Default = 1850, Min = IPEndPoint.MinPort, Max = IPEndPoint.MaxPort,
            Description = "The port to connect to on the user database server.")]
        // Billing:Encryptor is purposely not documented. The EncryptionVIE module is the only usable option.
        [ConfigHelp("Billing", "BandwidthLimiterProvider", ConfigScope.Global,
            Description = "The bandwidth limiter provider to use for the connection to the user database server.")]
        private bool MainloopTimer_DoWork()
        {
            lock (_lock)
            {
                if (_state == BillingState.NoSocket)
                {
                    string? ipAddressStr = _configManager.GetStr(_configManager.Global, "Billing", "IP");
                    int port = _configManager.GetInt(_configManager.Global, "Billing", "Port", BillingSettings.Port.Default);
                    string encryptorName = _configManager.GetStr(_configManager.Global, "Billing", "Encryptor") ?? EncryptionVIE.InterfaceIdentifier;
                    string bandwidthLimiterProviderName = _configManager.GetStr(_configManager.Global, "Billing", "BandwidthLimiterProvider") ?? BandwidthNoLimit.InterfaceIdentifier;

                    if (port < IPEndPoint.MinPort || port > IPEndPoint.MaxPort)
                    {
                        _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid Billing:Port (Min={IPEndPoint.MinPort}, Max={IPEndPoint.MaxPort}, Actual={port}). User database connectivity disabled.");
                        DropConnection(BillingState.Disabled);
                        return true;
                    }

                    if (string.IsNullOrWhiteSpace(ipAddressStr))
                    {
                        _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), "No Billing:IP set. User database connectivity disabled.");
                        DropConnection(BillingState.Disabled);
                        return true;
                    }

                    if (!IPAddress.TryParse(ipAddressStr, out IPAddress? ipAddress))
                    {
                        _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), "Invalid Billing:IP. Unable to parse as an IP address. User database connectivity disabled.");
                        DropConnection(BillingState.Disabled);
                        return true;
                    }

                    IPEndPoint billerEndpoint;
                    try
                    {
                        billerEndpoint = new(ipAddress, port);
                    }
                    catch (Exception ex)
                    {
                        _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid Billing:IP and Billing:Port combination. {ex.Message} User database connectivity disabled.");
                        DropConnection(BillingState.Disabled);
                        return true;
                    }

                    try
                    {
                        _cc = _networkClient.MakeClientConnection(billerEndpoint, this, encryptorName, bandwidthLimiterProviderName);
                    }
                    catch (Exception ex)
                    {
                        _cc = null;
                        _state = BillingState.Disabled; // an exception means it was a serious problem and we shouldn't retry
                        _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Unable to make client connection. {ex}");
                    }

                    if (_cc is not null)
                    {
                        _state = BillingState.Connecting;
                        _logManager.LogM(LogLevel.Info, nameof(BillingUdp), $"Connecting to user database server at {ipAddress}:{port}.");
                    }
                    else if (_state != BillingState.Disabled)
                    {
                        _state = BillingState.Retry;
                    }

                    _lastEvent = DateTime.UtcNow;
                }
                else if (_state == BillingState.Connecting)
                {
                    // just wait
                }
                else if (_state == BillingState.WaitLogin)
                {
                    /* this billing protocol doesn't respond to the login packet,
                     * but process_packet will set the next state when it gets any
                     * packet. */
                    /* um, but only ssc proactively sends us a packet after a good
                     * login. for others, assume good after a few seconds without
                     * getting kicked off. */
                    if ((DateTime.UtcNow - _lastEvent).TotalSeconds >= 5)
                    {
                        LoggedIn();
                    }
                }
                else if (_state == BillingState.LoggedIn)
                {
                    DateTime now = DateTime.UtcNow;

                    // Keep alive ping
                    if ((now - _lastEvent).TotalSeconds >= 60)
                    {
                        ReadOnlySpan<byte> packet = [(byte)S2BPacketType.Ping];
                        _networkClient.SendPacket(_cc!, packet, NetSendFlags.Reliable);
                        _lastEvent = now;
                    }

                    // Session reattach
                    DoReattachWork(now);

                    // Interrupted Auths
                    if (_interruptedAuthsDampTime == null || (now - _interruptedAuthsDampTime.Value).TotalSeconds >= 10)
                    {
                        _interruptedAuths /= 2;
                        _interruptedAuthsDampTime = now;
                    }

                    // Banner upload
                    while (_bannerUploadDictionary.Count > 0
                        && Interlocked.CompareExchange(ref _bannerUploadPendingCount, 0, 0) < _cfgMaxConcurrentBannerUpload)
                    {
                        // Send one, doesn't matter which.
                        int? playerId = null;

                        foreach (KeyValuePair<int, S2B_UserBanner> kvp in _bannerUploadDictionary)
                        {
                            playerId = kvp.Key;
                            S2B_UserBanner packet = kvp.Value;
                            _networkClient.SendWithCallback(_cc!, MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref packet, 1)), _mainloop_ReliableCallback_BannerComplete);
                            Interlocked.Increment(ref _bannerUploadPendingCount);
                            break;
                        }

                        if (playerId is not null)
                        {
                            _bannerUploadDictionary.Remove(playerId.Value);
                        }
                    }
                }
                else if (_state == BillingState.Retry)
                {
                    if (DateTime.UtcNow - _lastEvent > _cfgRetryTimeSpan)
                        _state = BillingState.NoSocket;
                }
            }

            return true;
        }

        #region Callbacks

        private void Callback_NewPlayer(Player player, bool isNew)
        {
            if (player is null || isNew)
            {
                return;
            }

            // The player is being removed.
            CleanupPlayer(player);
        }

        private void Callback_PlayerAction(Player player, PlayerAction action, Arena? arena)
        {
            if (player is null || !player.TryGetExtraData(_pdKey, out PlayerData? playerData))
                return;

            lock (_lock)
            {
                if (action == PlayerAction.Disconnect)
                {
                    CleanupPlayer(player);
                }
                else if (action == PlayerAction.EnterArena && arena!.IsPublic)
                {
                    if (playerData.LoadedScore != null)
                    {
                        if (_cfgLoadPublicPlayerScores && _arenaPlayerStats is not null)
                        {
                            _arenaPlayerStats.SetStat(player, StatCodes.KillPoints, PersistInterval.Reset, playerData.LoadedScore.Value.Points);
                            _arenaPlayerStats.SetStat(player, StatCodes.FlagPoints, PersistInterval.Reset, playerData.LoadedScore.Value.FlagPoints);
                            _arenaPlayerStats.SetStat(player, StatCodes.Kills, PersistInterval.Reset, playerData.LoadedScore.Value.Kills);
                            _arenaPlayerStats.SetStat(player, StatCodes.Deaths, PersistInterval.Reset, playerData.LoadedScore.Value.Deaths);
                            _arenaPlayerStats.SetStat(player, StatCodes.FlagPickups, PersistInterval.Reset, playerData.LoadedScore.Value.Flags);
                        }

                        playerData.LoadedScore = null;
                    }
                }
                else if (action == PlayerAction.LeaveArena && arena!.IsPublic && _cfgSavePublicPlayerScores && _arenaPlayerStats is not null)
                {
                    if (!_arenaPlayerStats.TryGetStat(player, StatCodes.KillPoints, PersistInterval.Reset, out long killPoints))
                        killPoints = 0;

                    if (!_arenaPlayerStats.TryGetStat(player, StatCodes.FlagPoints, PersistInterval.Reset, out long flagPoints))
                        flagPoints = 0;

                    if (!_arenaPlayerStats.TryGetStat(player, StatCodes.Kills, PersistInterval.Reset, out ulong kills))
                        kills = 0;

                    if (!_arenaPlayerStats.TryGetStat(player, StatCodes.Deaths, PersistInterval.Reset, out ulong deaths))
                        deaths = 0;

                    if (!_arenaPlayerStats.TryGetStat(player, StatCodes.FlagPickups, PersistInterval.Reset, out ulong flagPickups))
                        flagPickups = 0;

                    playerData.SavedScore = new PlayerScore(
                        (ushort)kills,
                        (ushort)deaths,
                        (ushort)flagPickups,
                        (int)killPoints,
                        (int)flagPoints);
                }
            }
        }

        private void CleanupPlayer(Player player)
        {
            if (!player.TryGetExtraData(_pdKey, out PlayerData? playerData))
                return;

            lock (_lock)
            {
                if (playerData.AuthRequest is not null)
                {
                    // Disconnected while waiting for auth.
                    if (playerData.IsKnownToBiller)
                    {
                        _pendingAuths--;
                        _interruptedAuths++;
                    }

                    playerData.AuthRequest = null;
                }

                _bannerUploadDictionary.Remove(player.Id);

                if (playerData.IsKnownToBiller)
                {
                    SendUserLogoff(playerData);
                    playerData.IsKnownToBiller = false;
                }
                else if (playerData.Reattach is ReattachState.Pending or ReattachState.TimedOut
                    && playerData.ConnectionId is int connectionId
                    && _reattachRun is not null
                    && _reattachRun.Remove(connectionId)
                    && _state == BillingState.LoggedIn)
                {
                    // The billing server was asked to give the player's session back and has yet to
                    // answer. It handles what it is sent in order, so this ends the session if it does
                    // give it back, and is ignored if it does not.
                    SendUserLogoff(playerData);
                }

                playerData.Reattach = ReattachState.None;

                // Anything the billing server sends for this connection ID from now on is ignored.
                ReleaseConnectionId(playerData);
            }
        }

        /// <summary>
        /// Gives a player a new connection ID for a login being sent to the billing server, replacing any connection ID it had.
        /// </summary>
        /// <remarks>
        /// The <see cref="_lock"/> must be held.
        /// </remarks>
        /// <param name="player">The player.</param>
        /// <param name="playerData">The player's data.</param>
        /// <returns>The connection ID.</returns>
        private int AssignConnectionId(Player player, PlayerData playerData)
        {
            // A response to an earlier login attempt is not for this one.
            ReleaseConnectionId(playerData);

            // Non-negative, since a connection ID of -1 has special meaning in some packets (e.g., all players).
            // Skips any still in use, in case of wrapping around.
            int connectionId;

            do
            {
                connectionId = _nextConnectionId;
                _nextConnectionId = connectionId == int.MaxValue ? 0 : connectionId + 1;
            }
            while (!_connectionIdToPlayer.TryAdd(connectionId, player));

            playerData.ConnectionId = connectionId;
            return connectionId;
        }

        /// <summary>
        /// Removes a player's connection ID, if it has one, so that it no longer maps to the player.
        /// </summary>
        /// <remarks>
        /// The <see cref="_lock"/> must be held.
        /// </remarks>
        /// <param name="playerData">The player's data.</param>
        private void ReleaseConnectionId(PlayerData playerData)
        {
            if (playerData.ConnectionId is int connectionId)
            {
                _connectionIdToPlayer.Remove(connectionId);
                playerData.ConnectionId = null;
            }
        }

        /// <summary>
        /// Gets the player that the billing server knows by a connection ID.
        /// </summary>
        /// <remarks>
        /// The <see cref="_lock"/> must be held.
        /// </remarks>
        /// <param name="connectionId">The connection ID.</param>
        /// <returns>The player, or <see langword="null"/> if no player currently has the connection ID.</returns>
        private Player? GetPlayerByConnectionId(int connectionId)
        {
            return _connectionIdToPlayer.TryGetValue(connectionId, out Player? player) ? player : null;
        }

        private void SendUserLogoff(PlayerData playerData)
        {
            if (playerData.ConnectionId is not int connectionId)
                return;

            S2B_UserLogoff packet = new(
                connectionId,
                0, // TODO: put real reason here
                0, 0, 0, 0); // TODO: get real latency numbers

            ReadOnlySpan<byte> packetBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref packet, 1));

            if (_cfgSavePublicPlayerScores && playerData.SavedScore != null)
            {
                packet.Score = playerData.SavedScore.Value;
                _networkClient.SendPacket(_cc!, packetBytes, NetSendFlags.Reliable);
            }
            else
            {
                _networkClient.SendPacket(_cc!, packetBytes[..S2B_UserLogoff.LengthWithoutScore], NetSendFlags.Reliable);
            }
        }

        private void Callback_ChatMessage(Arena? arena, Player? player, ChatMessageType type, ChatSound sound, Player? toPlayer, short freq, ReadOnlySpan<char> message)
        {
            if (player is null || !player.TryGetExtraData(_pdKey, out PlayerData? playerData))
                return;

            lock (_lock)
            {
                if (!playerData.IsKnownToBiller || playerData.ConnectionId is not int connectionId)
                    return;

                if (type == ChatMessageType.Chat)
                {
                    Span<byte> packetBytes = stackalloc byte[S2B_UserChannelChat.MaxLength];
                    ref S2B_UserChannelChat packet = ref MemoryMarshal.AsRef<S2B_UserChannelChat>(packetBytes);
                    packet = new(connectionId);
                    ReadOnlySpan<char> channel = message.GetToken(';', out ReadOnlySpan<char> remaining);

                    // Note that this supports a channel name in place of the usual channel number.
                    // e.g., ;foo;this is a message to the foo channel
                    // Most billers probably don't support this feature yet.
                    if (!channel.IsEmpty
                        && StringUtils.DefaultEncoding.GetByteCount(channel) < S2B_UserChannelChat.ChannelInlineArray.Length // < to allow for the null-terminator
                        && remaining.Length > 0) // found ;
                    {
                        packet.Channel.Set(channel);
                        message = remaining[1..]; // skip the ;
                    }
                    else
                    {
                        packet.Channel.Set("1");
                    }

                    int length = S2B_UserChannelChat.SetText(packetBytes, message);

                    _networkClient.SendPacket(_cc!, packetBytes[..length], NetSendFlags.Reliable);
                }
                else if (type == ChatMessageType.RemotePrivate && toPlayer is null) // remote private message to a player not on the server
                {
                    Span<byte> packetBytes = stackalloc byte[S2B_UserPrivateChat.MaxLength];
                    ref S2B_UserPrivateChat packet = ref MemoryMarshal.AsRef<S2B_UserPrivateChat>(packetBytes);
                    packet = new(
                        -1, // for some odd reason ConnectionID >= 0 indicates global broadcast message
                        1,
                        2,
                        (byte)sound);

                    ReadOnlySpan<char> toName = message.GetToken(':', out ReadOnlySpan<char> remaining);
                    if (toName.IsEmpty || remaining.Length < 1)
                    {
                        _logManager.LogP(LogLevel.Malicious, nameof(BillingUdp), player, "Malformed remote private message");
                    }
                    else
                    {
                        StringBuilder sb = _objectPoolManager.StringBuilderPool.Get();
                        int bytesWritten;

                        try
                        {
                            sb.Append($":{toName}:({player.Name})>{remaining[1..]}");

                            Span<char> textBuffer = stackalloc char[Math.Min(S2B_UserPrivateChat.MaxTextChars, sb.Length)];
                            sb.CopyTo(0, textBuffer, textBuffer.Length);

                            bytesWritten = S2B_UserPrivateChat.SetText(packetBytes, textBuffer);
                        }
                        finally
                        {
                            _objectPoolManager.StringBuilderPool.Return(sb);
                        }

                        _networkClient.SendPacket(_cc!, packetBytes[..bytesWritten], NetSendFlags.Reliable);
                    }
                }
            }
        }

        private void Callback_BannerSet(Player player, ref readonly Banner banner, bool isFromPlayer)
        {
            if (!isFromPlayer)
                return;

            if (player is null || !player.TryGetExtraData(_pdKey, out PlayerData? playerData))
                return;

            lock (_lock)
            {
                if (!playerData.IsKnownToBiller || playerData.ConnectionId is not int connectionId)
                    return;

                _bannerUploadDictionary[player.Id] = new S2B_UserBanner(connectionId, in banner);
            }
        }

        #endregion

        #region Command Handlers

        [CommandHelp(
            Targets = CommandTarget.Player | CommandTarget.None,
            Args = null,
            Description = """
                Displays the usage information (current hours and minutes logged in, and
                total hours and minutes logged in), as well as the first login time, of
                the target player, or you if no target.
                """)]
        private void Command_usage(ReadOnlySpan<char> commandName, ReadOnlySpan<char> parameters, Player player, ITarget target)
        {
            if (!target.TryGetPlayerTarget(out Player? targetPlayer))
                targetPlayer = player;

            if (!((IBilling)this).TryGetUsage(targetPlayer, out TimeSpan usage, out DateTime? firstLoginTimestamp))
            {
                _chat.SendMessage(player, $"Usage unknown for {targetPlayer.Name}.");
                return;
            }

            TimeSpan session = DateTime.UtcNow - targetPlayer.ConnectTime;

            _chat.SendMessage(player, $"Usage: {targetPlayer.Name}");
            _chat.SendMessage(player, $"session: {session}");
            _chat.SendMessage(player, $"  total: {session + usage}");

            if (firstLoginTimestamp is not null)
                _chat.SendMessage(player, $"first played: {firstLoginTimestamp.Value}");
        }

        [CommandHelp(
            Targets = CommandTarget.Player | CommandTarget.None,
            Args = null,
            Description = "Displays the user database id of the target player, or yours if no target.")]
        private void Command_userid(ReadOnlySpan<char> commandName, ReadOnlySpan<char> parameters, Player player, ITarget target)
        {
            if (!target.TryGetPlayerTarget(out Player? targetPlayer))
                targetPlayer = player;

            if (((IBilling)this).TryGetUserId(targetPlayer, out uint userId))
            {
                _chat.SendMessage(player, $"{targetPlayer.Name} has User ID {userId}");
            }
            else
            {
                _chat.SendMessage(player, $"User ID unknown for {targetPlayer.Name}");
            }
        }

        [CommandHelp(
            Targets = CommandTarget.None,
            Args = "status|drop|connect|identity",
            Description = """
                The subcommand 'status' reports the status of the user database server
                connection. 'drop' disconnects the connection if it's up. 'connect'
                reconnects after dropping or failed login. 'identity' prints out the
                server's identity if the billing server provided one.
                """)]
        private void Command_userdbadm(ReadOnlySpan<char> commandName, ReadOnlySpan<char> parameters, Player player, ITarget target)
        {
            lock (_lock)
            {
                if (parameters.Equals("drop", StringComparison.OrdinalIgnoreCase))
                {
                    DropConnection(BillingState.Disabled);
                    _chat.SendMessage(player, "User database connection disabled.");
                }
                else if (parameters.Equals("connect", StringComparison.OrdinalIgnoreCase))
                {
                    if (_state == BillingState.LoginFailed || _state == BillingState.Disabled || _state == BillingState.Retry)
                    {
                        _state = BillingState.NoSocket;
                        _chat.SendMessage(player, "User database connection reactivated.");
                    }
                    else
                    {
                        _chat.SendMessage(player, "User database server connection already active.");
                    }
                }
                else if (parameters.Equals("identity", StringComparison.OrdinalIgnoreCase))
                {
                    if (_identity is not null && _identity.Length > 0)
                    {
                        _chat.SendMessage(player, $"Identity ({_identity.Length} bytes):");

                        StringBuilder sb = _objectPoolManager.StringBuilderPool.Get();

                        try
                        {
                            foreach (byte b in _identity)
                            {
                                if (sb.Length > 0)
                                    sb.Append(' ');

                                sb.Append($"{b:X2}");
                            }

                            _chat.SendWrappedText(player, sb);
                        }
                        finally
                        {
                            _objectPoolManager.StringBuilderPool.Return(sb);
                        }
                    }
                    else
                    {
                        _chat.SendMessage(player, "Identity not found.");
                    }
                }
                else
                {
                    // Billing status
                    string status = _state switch
                    {
                        BillingState.NoSocket => "not connected yet",
                        BillingState.Connecting => "connecting",
                        BillingState.WaitLogin => "waiting for login response",
                        BillingState.LoggedIn => "logged in",
                        BillingState.Retry => "waiting to retry",
                        BillingState.LoginFailed => "disabled (login failed)",
                        BillingState.Disabled => "disabled (by user)",
                        _ => "unknown",
                    };

                    _chat.SendMessage(player, $"User database status: {status}  Pending auths: {_pendingAuths}");

                    StringBuilder bwLimitBuilder = _objectPoolManager.StringBuilderPool.Get();

                    try
                    {
                        // Connection stats
                        if (_cc is not null)
                        {
                            NetConnectionStats stats = new() { BandwidthLimitInfo = bwLimitBuilder };
                            _networkClient.GetConnectionStats(_cc, ref stats);

                            _chat.SendMessage(player, $"IP: {stats.IPEndPoint.Address}  Port: {stats.IPEndPoint.Port}  Encryption: {stats.EncryptorName}");
                            _chat.SendMessage(player, $"Bytes:  Sent: {stats.BytesSent}  Received: {stats.BytesReceived}");
                            _chat.SendMessage(player, $"Packets:  Sent: {stats.PacketsSent}  Received: {stats.PacketsReceived}  Dropped: {stats.PacketsDropped}");
                            _chat.SendMessage(player, $"Reliable Packets: Sent: {stats.ReliablePacketsSent}  Received: {stats.ReliablePacketsReceived}");
                            _chat.SendMessage(player, $"Reliable: Dups: {stats.RelDups} {stats.RelDups * 100d / stats.ReliablePacketsReceived:F2}%  Resends: {stats.Retries} {stats.Retries * 100d / stats.ReliablePacketsSent:F2}%");
                            _chat.SendMessage(player, $"Reliable S2B Packetloss: {((stats.Retries == 0) ? 0d : ((stats.Retries - stats.AckDups) * 100d / stats.ReliablePacketsSent)):F2}%");

                            StringBuilder sb = _objectPoolManager.StringBuilderPool.Get();

                            try
                            {
                                sb.Append($"BW limit: ");
                                sb.Append(bwLimitBuilder);
                                _chat.SendMessage(player, sb);
                            }
                            finally
                            {
                                _objectPoolManager.StringBuilderPool.Return(sb);
                            }
                        }
                    }
                    finally
                    {
                        _objectPoolManager.StringBuilderPool.Return(bwLimitBuilder);
                    }
                }
            }
        }

        private void DefaultCommandReceived(ReadOnlySpan<char> commandName, ReadOnlySpan<char> line, Player player, ITarget target)
        {
            if (player is null || !player.TryGetExtraData(_pdKey, out PlayerData? playerData))
                return;

            lock (_lock)
            {
                if (!playerData.IsKnownToBiller || playerData.ConnectionId is not int connectionId)
                    return;

                if (target.Type != TargetType.Arena)
                {
                    _logManager.LogP(LogLevel.Drivel, nameof(BillingUdp), player, $"Unknown command with bad target: '{line}'.");
                    return;
                }

                if (_chat.GetPlayerChatMask(player).IsRestricted(ChatMessageType.BillerCommand))
                    return;

                Span<byte> packetBytes = stackalloc byte[S2B_UserCommand.MaxLength];
                ref S2B_UserCommand packet = ref MemoryMarshal.AsRef<S2B_UserCommand>(packetBytes);
                packet = new(connectionId);
                int length;

                if (line.StartsWith("chat=", StringComparison.OrdinalIgnoreCase) || line.StartsWith("chat ", StringComparison.OrdinalIgnoreCase))
                {
                    length = RewriteChatCommand(player, line, packetBytes);
                }
                else
                {
                    // Write the command prepended with the question mark.
                    length = S2B_UserCommand.SetText(packetBytes, line, true);
                }

                _networkClient.SendPacket(_cc!, packetBytes[..length], NetSendFlags.Reliable);
            }


            [ConfigHelp("Billing", "StaffChats", ConfigScope.Global, Description = "Comma separated staff chat list.")]
            [ConfigHelp("Billing", "StaffChatPrefix", ConfigScope.Global, Description = "Secret prefix to prepend to staff chats.")]
            [ConfigHelp("Billing", "LocalChats", ConfigScope.Global, Description = "Comma separated local chat list.")]
            [ConfigHelp("Billing", "LocalChatPrefix", ConfigScope.Global, Description = "Secret prefix to prepend to local chats.")]
            int RewriteChatCommand(Player player, ReadOnlySpan<char> line, Span<byte> packetBytes)
            {
                static bool FindChat(ReadOnlySpan<char> searchFor, ReadOnlySpan<char> list)
                {
                    if (searchFor.IsEmpty || list.IsEmpty)
                        return false;

                    ReadOnlySpan<char> chatName;
                    while ((chatName = list.GetToken(',', out list)).Length > 0)
                    {
                        if (searchFor.Equals(chatName, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }

                    return false;
                }

                ReadOnlySpan<char> staffChats = _configManager.GetStr(_configManager.Global, "Billing", "StaffChats");
                ReadOnlySpan<char> staffPrefix = _configManager.GetStr(_configManager.Global, "Billing", "StaffChatPrefix");
                ReadOnlySpan<char> localChats = _configManager.GetStr(_configManager.Global, "Billing", "LocalChats");
                ReadOnlySpan<char> localPrefix = _configManager.GetStr(_configManager.Global, "Billing", "LocalChatPrefix");

                line = line[5..]; // skip "chat=" or "chat " (there is no ? at the beginning, it was already removed)

                StringBuilder sb = _objectPoolManager.StringBuilderPool.Get();

                try
                {
                    sb.Append("?chat=");

                    ReadOnlySpan<char> chatName;
                    while ((chatName = line.GetToken(',', out line)).Length > 0)
                    {
                        chatName = chatName.Trim();
                        if (chatName.Length <= 0 || chatName.Length > 31)
                            continue;

                        bool addComma = sb.Length > 6;

                        if (!localChats.IsWhiteSpace()
                            && FindChat(chatName, localChats))
                        {
                            if ((localPrefix.Length + 4 + chatName.Length) > 31
                                || (localPrefix.Length + 4 + chatName.Length + sb.Length + (addComma ? 1 : 0)) > S2B_UserCommand.MaxTextChars)
                            {
                                continue;
                            }

                            if (addComma)
                                sb.Append(',');

                            sb.Append("$l$");
                            sb.Append(localPrefix);
                            sb.Append('|');
                            sb.Append(chatName);
                        }
                        else if (!staffChats.IsWhiteSpace()
                            && FindChat(chatName, staffChats)
                            && _capabilityManager.HasCapability(player, Constants.Capabilities.SendModChat))
                        {
                            if ((staffPrefix.Length + 4 + chatName.Length) > 31
                                || (staffPrefix.Length + 4 + chatName.Length + sb.Length + (addComma ? 1 : 0)) > S2B_UserCommand.MaxTextChars)
                            {
                                continue;
                            }

                            if (addComma)
                                sb.Append(',');

                            sb.Append("$s$");
                            sb.Append(staffPrefix);
                            sb.Append('|');
                            sb.Append(chatName);
                        }
                        else
                        {
                            if (chatName.Length > 31
                                || chatName.Length + sb.Length + (addComma ? 1 : 0) > S2B_UserCommand.MaxTextChars)
                            {
                                continue;
                            }

                            if (addComma)
                                sb.Append(',');

                            sb.Append(chatName);
                        }
                    }

                    Span<char> textBuffer = stackalloc char[Math.Min(S2B_UserCommand.MaxTextChars, sb.Length)];
                    sb.CopyTo(0, textBuffer, textBuffer.Length);
                    return S2B_UserCommand.SetText(packetBytes, textBuffer, false);
                }
                finally
                {
                    _objectPoolManager.StringBuilderPool.Return(sb);
                }
            }
        }

        #endregion

        private void FallbackDone(Player player, BillingFallbackResult fallbackResult)
        {
            if (player is null || !player.TryGetExtraData(_pdKey, out PlayerData? playerData))
                return;

            lock (_lock)
            {
                if (playerData.AuthRequest is null)
                {
                    _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), "Unexpected billing fallback response.");
                    return;
                }

                IAuthResult result = playerData.AuthRequest.Result;

                if (fallbackResult == BillingFallbackResult.Match)
                {
                    // Correct password, player is ok and authenticated.
                    result.Code = AuthCode.OK;
                    result.Authenticated = true;

                    ReadOnlySpan<byte> nameBytes = ((ReadOnlySpan<byte>)playerData.AuthRequest.LoginPacket.Name).SliceNullTerminated();
                    Span<char> nameChars = stackalloc char[StringUtils.DefaultEncoding.GetCharCount(nameBytes)];
                    int decodedCharCount = StringUtils.DefaultEncoding.GetChars(nameBytes, nameChars);
                    Debug.Assert(nameChars.Length == decodedCharCount);
                    result.SetName(nameChars);
                    result.SetSendName(nameChars);

                    result.SetSquad("");
                    _logManager.LogP(LogLevel.Info, nameof(BillingUdp), player, "Fallback: authenticated.");
                }
                else if (fallbackResult == BillingFallbackResult.NotFound)
                {
                    // Add ^ in front of name and accept as unauthenticated.
                    result.Code = AuthCode.OK;
                    result.Authenticated = false;

                    ReadOnlySpan<byte> nameBytes = ((ReadOnlySpan<byte>)playerData.AuthRequest.LoginPacket.Name).SliceNullTerminated();
                    int charCount = StringUtils.DefaultEncoding.GetCharCount(nameBytes);
                    Span<char> nameChars = stackalloc char[1 + charCount];
                    nameChars[0] = '^';
                    int decodedCharCount = StringUtils.DefaultEncoding.GetChars(nameBytes, nameChars[1..]);
                    Debug.Assert(charCount == decodedCharCount);
                    result.SetName(nameChars);
                    result.SetSendName(nameChars);

                    result.SetSquad("");
                    playerData.IsKnownToBiller = false;
                    playerData.IsUnauthenticated = true;
                    _logManager.LogP(LogLevel.Info, nameof(BillingUdp), player, "Fallback: no entry for this player.");
                }
                else // Mismatch or anything else
                {
                    result.Code = AuthCode.BadPassword;
                    result.Authenticated = false;
                    _logManager.LogP(LogLevel.Info, nameof(BillingUdp), player, "Fallback: invalid password.");
                }

                playerData.AuthRequest.Done();
                playerData.AuthRequest = null;
            }
        }

        private void LoggedIn()
        {
            if (_reattachPhase == ReattachPhase.None)
            {
                _chat.SendArenaMessage((Arena?)null, "Notice: Connection to user database server restored. Log in again for full functionality.");
                KickUnauthenticated();
            }
            else
            {
                // Who has to log in again is not known yet. Those that do are told when it is.
                _chat.SendArenaMessage((Arena?)null, "Notice: Connection to user database server restored.");
            }

            _state = BillingState.LoggedIn;
            _identity = null;

            _logManager.LogM(LogLevel.Info, nameof(BillingUdp), "Logged in to user database server.");
        }

        private void DropConnection(BillingState newState)
        {
            // Only announce if changing from LoggedIn
            if (_state == BillingState.LoggedIn)
            {
                _chat.SendArenaMessage((Arena?)null, "Notice: Connection to user database server lost.");
            }

            // Players whose login was sent to the billing server and not yet answered. The answer is not
            // coming now, so they are authenticated without it instead of being left waiting.
            HashSet<Player> interruptedSet = _objectPoolManager.PlayerSetPool.Get();

            try
            {
                // Clear IsKnownToBiller values
                _playerData.Lock();

                try
                {
                    foreach (Player player in _playerData.Players)
                    {
                        if (player.TryGetExtraData(_pdKey, out PlayerData? playerData))
                        {
                            if (playerData.IsKnownToBiller && playerData.AuthRequest is not null)
                            {
                                interruptedSet.Add(player);
                            }
                            else if (playerData.IsKnownToBiller && _cfgSessionReattach)
                            {
                                // Logged in through the billing server, which may be asked to give the
                                // session back when the connection is restored.
                                playerData.Reattach = ReattachState.Held;
                            }
                            else if (playerData.Reattach != ReattachState.None)
                            {
                                // The connection was lost again before the billing server answered for
                                // the player, so there is still a session to ask for.
                                playerData.Reattach = ReattachState.Held;
                            }

                            playerData.IsKnownToBiller = false;
                        }
                    }
                }
                finally
                {
                    _playerData.Unlock();
                }

                // Every login that was counted is one of those, or belongs to a player who has since
                // left. Either way the billing server will never answer it.
                _pendingAuths = 0;

                _reattachPhase = ReattachPhase.None;
                _reattachRun = null;
                _reattachResults.Clear();

                // Done after releasing the player data lock, since completing a login takes it for writing.
                foreach (Player player in interruptedSet)
                {
                    if (player.TryGetExtraData(_pdKey, out PlayerData? playerData) && playerData.AuthRequest is not null)
                    {
                        _logManager.LogP(LogLevel.Info, nameof(BillingUdp), player, "Login interrupted by the loss of the user database server connection, using fallback.");
                        AuthenticateWithFallback(player, playerData.AuthRequest);
                    }
                }
            }
            finally
            {
                _objectPoolManager.PlayerSetPool.Return(interruptedSet);
            }

            // Close the client connection
            if (_cc is not null)
            {
                // Send the billing server disconnect packet and then finally drop the connection only after the packet is ACK'd.
                _networkClient.SendWithCallback(_cc, [(byte)S2BPacketType.ServerDisconnect], _mainloop_ReliableCallback_ServerDisconnect);
            }

            _state = newState;
            _lastEvent = DateTime.UtcNow;

            if (_state == BillingState.Retry)
            {
                _logManager.LogM(LogLevel.Info, nameof(BillingUdp), $"Lost connection to user database server (auto-retry in {_cfgRetryTimeSpan.TotalSeconds} seconds).");
            }
        }

        #region Session reattach

        private void ProcessBillerCapabilities(Span<byte> data)
        {
            if (!BillingSessionReattachRun.TryReadCapabilities(data, out B2S_BillerCapabilities capabilities))
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid {nameof(B2S_BillerCapabilities)} - length ({data.Length}).");
                return;
            }

            if (_reattachPhase != ReattachPhase.AwaitingCapabilities)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Unexpected {nameof(B2S_BillerCapabilities)}.");
                return;
            }

            if (!capabilities.SupportsSessionReattach)
            {
                _logManager.LogM(LogLevel.Info, nameof(BillingUdp), "The user database server does not support session reattach.");
                EndReattach(false);
                return;
            }

            // The time the billing server allows is counted from when it was sent the connect packet.
            TimeSpan window = TimeSpan.FromSeconds(capabilities.ReattachWindowSeconds);
            TimeSpan margin = window > ReattachStopMargin * 2 ? ReattachStopMargin : window / 2;
            DateTime now = DateTime.UtcNow;

            _reattachRun = new BillingSessionReattachRun(
                capabilities.ReattachMaxEntries,
                capabilities.ReattachMaxUnanswered,
                ReattachPacketTimeout,
                _serverConnectTime + window - margin);

            int count = 0;

            _playerData.Lock();

            try
            {
                foreach (Player player in _playerData.Players)
                {
                    // A player who logged in since the connection was restored has a session already.
                    if (player.TryGetExtraData(_pdKey, out PlayerData? playerData)
                        && playerData.Reattach == ReattachState.Held
                        && !playerData.IsKnownToBiller
                        && playerData.AuthRequest is null
                        && playerData.ConnectionId is int connectionId)
                    {
                        // Asked for by the connection ID the session was created with.
                        _reattachRun.Add(connectionId, playerData.BillingUserId, playerData.BillerName);
                        playerData.Reattach = ReattachState.Pending;
                        count++;
                    }
                }
            }
            finally
            {
                _playerData.Unlock();
            }

            _reattachPhase = ReattachPhase.Running;
            _logManager.LogM(LogLevel.Info, nameof(BillingUdp), $"Asking the user database server to restore the sessions of {count} player(s).");

            SendReattachPackets(now);
        }

        private void ProcessSessionReattachResponse(Span<byte> data)
        {
            DateTime now = DateTime.UtcNow;

            if (_reattachRun is null || !_reattachRun.TryProcessResponse(now, data, _reattachResults))
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid or unexpected {nameof(B2SPacketType.SessionReattachResponse)} - length ({data.Length}).");
                return;
            }

            ApplyReattachResults();

            // The answer is what makes room for the next packet. There is no other pacing.
            if (_reattachPhase == ReattachPhase.Running)
                SendReattachPackets(now);
        }

        private void DoReattachWork(DateTime now)
        {
            if (_reattachPhase == ReattachPhase.AwaitingCapabilities)
            {
                // A billing server that supports it answers the capabilities packet straight away.
                if (now - _serverConnectTime >= ReattachCapabilitiesTimeout)
                {
                    _logManager.LogM(LogLevel.Drivel, nameof(BillingUdp), "The user database server did not say that it supports session reattach.");
                    EndReattach(false);
                }
            }
            else if (_reattachPhase == ReattachPhase.Running)
            {
                _reattachRun!.CheckTimeouts(now, _reattachResults);
                ApplyReattachResults();
                SendReattachPackets(now);
            }
        }

        /// <summary>
        /// Sends as many session reattach packets as the billing server allows to be unanswered, and
        /// the packet that ends it once there is nothing left to send or wait for.
        /// </summary>
        private void SendReattachPackets(DateTime now)
        {
            Span<byte> buffer = stackalloc byte[BillingSessionReattachRun.MaxPacketLength];

            while (_reattachRun!.TryWriteNextPacket(now, buffer, out int bytesWritten))
            {
                _networkClient.SendPacket(_cc!, buffer[..bytesWritten], NetSendFlags.Reliable);
            }

            if (_reattachRun.IsComplete)
            {
                // Sent even if there was nobody to ask for, since it is what tells the billing server
                // to close the sessions that were not asked for.
                int length = _reattachRun.WriteEnd(buffer);
                _networkClient.SendPacket(_cc!, buffer[..length], NetSendFlags.Reliable);

                EndReattach(true);
            }
        }

        /// <summary>
        /// Ends the wait for sessions to be restored, and tells the players who are left without one.
        /// </summary>
        /// <param name="ran">Whether the billing server was asked. If not, it does not support it.</param>
        private void EndReattach(bool ran)
        {
            // The run is kept after it has ended, for an answer that arrives after it was given up on.
            _reattachPhase = ran ? ReattachPhase.Ended : ReattachPhase.None;

            HashSet<Player> set = _objectPoolManager.PlayerSetPool.Get();

            try
            {
                _playerData.Lock();

                try
                {
                    foreach (Player player in _playerData.Players)
                    {
                        if (!player.TryGetExtraData(_pdKey, out PlayerData? playerData))
                            continue;

                        if (!ran)
                            playerData.Reattach = ReattachState.None;

                        if (!playerData.IsKnownToBiller
                            && player.Status == PlayerState.Playing
                            && !(playerData.IsUnauthenticated && _cfgKickUnauthenticatedOnReconnect)) // told as they are kicked
                        {
                            set.Add(player);
                        }
                    }
                }
                finally
                {
                    _playerData.Unlock();
                }

                if (set.Count > 0)
                    _chat.SendSetMessage(set, "Notice: Log in again for full functionality.");
            }
            finally
            {
                _objectPoolManager.PlayerSetPool.Return(set);
            }

            KickUnauthenticated();
        }

        /// <summary>
        /// Kicks the players who were let in without being authenticated, now that there is a
        /// billing server to authenticate them with.
        /// </summary>
        /// <remarks>
        /// Only those let in with a ^ in front of their name. A player who was authenticated, by the
        /// billing server before the connection was lost or by the fallback while it was, is who they
        /// say they are and stays.
        /// </remarks>
        private void KickUnauthenticated()
        {
            if (!_cfgKickUnauthenticatedOnReconnect)
                return;

            HashSet<Player> set = _objectPoolManager.PlayerSetPool.Get();

            try
            {
                _playerData.Lock();

                try
                {
                    foreach (Player player in _playerData.Players)
                    {
                        if (player.TryGetExtraData(_pdKey, out PlayerData? playerData) && playerData.IsUnauthenticated)
                            set.Add(player);
                    }
                }
                finally
                {
                    _playerData.Unlock();
                }

                if (set.Count == 0)
                    return;

                _chat.SendSetMessage(set, "Notice: You were let in without being authenticated. Log in again now that the user database server is available.");

                // Done after releasing the player data lock, since kicking takes it for writing.
                foreach (Player player in set)
                {
                    _logManager.LogP(LogLevel.Info, nameof(BillingUdp), player, "Kicking, the player was let in without being authenticated and the user database server is available again.");
                    _playerData.KickPlayer(player);
                }
            }
            finally
            {
                _objectPoolManager.PlayerSetPool.Return(set);
            }
        }

        private void ApplyReattachResults()
        {
            foreach (BillingSessionReattachResult result in _reattachResults)
            {
                ApplyReattachResult(result);
            }

            _reattachResults.Clear();
        }

        private void ApplyReattachResult(BillingSessionReattachResult result)
        {
            // A player who leaves is taken out of the run, and its connection ID is released, so a result
            // is always for a player who is still here. The state is checked anyway.
            Player? player = GetPlayerByConnectionId(result.ConnectionId);
            if (player is null || !player.TryGetExtraData(_pdKey, out PlayerData? playerData))
                return;

            switch (result.Outcome)
            {
                case BillingSessionReattachOutcome.TimedOut:
                    if (playerData.Reattach == ReattachState.Pending)
                    {
                        playerData.Reattach = ReattachState.TimedOut;
                        _logManager.LogP(LogLevel.Warn, nameof(BillingUdp), player, "The user database server did not answer in time, session not restored.");
                    }
                    return;

                case BillingSessionReattachOutcome.NotSent:
                    if (playerData.Reattach == ReattachState.Pending)
                    {
                        playerData.Reattach = ReattachState.None;
                        _logManager.LogP(LogLevel.Warn, nameof(BillingUdp), player, "Ran out of time to ask the user database server, session not restored.");
                    }
                    return;

                case BillingSessionReattachOutcome.Answered:
                    if (playerData.Reattach != ReattachState.Pending)
                        return;
                    break;

                case BillingSessionReattachOutcome.AnsweredLate:
                    if (playerData.Reattach != ReattachState.TimedOut)
                        return;
                    break;

                default:
                    return;
            }

            playerData.Reattach = ReattachState.None;

            switch (result.Status)
            {
                case SessionReattachStatus.Accepted:
                    // The billing server follows this with the player's restrictions, which replace
                    // those held from before the connection was lost.
                    playerData.IsKnownToBiller = true;
                    _logManager.LogP(LogLevel.Info, nameof(BillingUdp), player, $"Session restored with user id {playerData.BillingUserId}.");
                    break;

                case SessionReattachStatus.AlreadyAttached:
                    _logManager.LogP(LogLevel.Info, nameof(BillingUdp), player, "Session not restored, the user database server already has one.");
                    break;

                case SessionReattachStatus.Banned:
                    // Banned since logging in. The billing server has sent the player the reason.
                    _logManager.LogP(LogLevel.Info, nameof(BillingUdp), player, "Session not restored, the player has been banned. Kicking.");
                    _playerData.KickPlayer(player);
                    break;

                default:
                    _logManager.LogP(LogLevel.Info, nameof(BillingUdp), player, $"Session not restored ({result.Status}).");
                    break;
            }
        }

        #endregion

        private void Mainloop_ReliableCallback_ServerDisconnect(IClientConnection connection, bool success)
        {
            if (success)
            {
                lock (_lock)
                {
                    if (_cc is not null)
                    {
                        _networkClient.DropConnection(_cc);
                    }
                }
            }
        }

        private void Mainloop_ReliableCallback_BannerComplete(IClientConnection connection, bool success)
        {
            Interlocked.Decrement(ref _bannerUploadPendingCount);
        }

        #region B2S packet handlers

        private void ProcessUserLogin(Span<byte> data)
        {
            if (data.Length < B2S_UserLogin.LengthWithoutScore)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid {nameof(B2S_UserLogin)} packet length ({data.Length}).");
                return;
            }

            ref B2S_UserLogin packet = ref MemoryMarshal.AsRef<B2S_UserLogin>(data);

            Player? player = GetPlayerByConnectionId(packet.ConnectionId);
            if (player is null)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Biller sent {nameof(B2S_UserLogin)} for unknown connection id {packet.ConnectionId}.");
                return;
            }

            if (!player.TryGetExtraData(_pdKey, out PlayerData? playerData))
                return;

            // IsKnownToBiller is false for a login that is not waiting on the billing server: one handed
            // to the fallback, including one interrupted by a dropped connection whose answer arrives
            // late, before the connection is fully closed.
            if (playerData.AuthRequest is null || !playerData.IsKnownToBiller)
            {
                _logManager.LogP(LogLevel.Warn, nameof(BillingUdp), player, $"Unexpected {nameof(B2S_UserLogin)} response.");
                return;
            }

            IAuthResult result = playerData.AuthRequest.Result;

            if (packet.Result == B2SUserLoginResult.Ok
                || packet.Result == B2SUserLoginResult.DemoVersion
                || packet.Result == B2SUserLoginResult.AskDemographics)
            {
                playerData.FirstLogin = packet.FirstLogin.ToDateTime();
                playerData.Usage = packet.Usage;
                playerData.BillingUserId = packet.UserId;
                playerData.BillerName = packet.Name;
                playerData.Reattach = ReattachState.None;

                // Note: ASSS has this commented out, but here we provide a config setting.
                if (_cfgLoadPublicPlayerScores && data.Length >= B2S_UserLogin.LengthWithScore)
                {
                    ref PlayerScore score = ref MemoryMarshal.AsRef<PlayerScore>(data[B2S_UserLogin.LengthWithoutScore..]);
                    playerData.LoadedScore = score;
                }
                else
                {
                    playerData.LoadedScore = null;
                }

                result.DemoData = packet.Result == B2SUserLoginResult.AskDemographics || packet.Result == B2SUserLoginResult.DemoVersion;
                result.Code = result.DemoData ? AuthCode.AskDemographics : AuthCode.OK;
                result.Authenticated = true;

                ReadOnlySpan<byte> nameBytes = ((ReadOnlySpan<byte>)packet.Name).SliceNullTerminated();
                Span<char> nameChars = stackalloc char[StringUtils.DefaultEncoding.GetCharCount(nameBytes)];
                int decodedCharCount = StringUtils.DefaultEncoding.GetChars(nameBytes, nameChars);
                Debug.Assert(nameChars.Length == decodedCharCount);
                result.SetName(nameChars);
                result.SetSendName(nameChars);

                ReadOnlySpan<byte> squadBytes = ((ReadOnlySpan<byte>)packet.Squad).SliceNullTerminated();
                Span<char> squadChars = stackalloc char[StringUtils.DefaultEncoding.GetCharCount(squadBytes)];
                decodedCharCount = StringUtils.DefaultEncoding.GetChars(squadBytes, squadChars);
                Debug.Assert(squadChars.Length == decodedCharCount);
                result.SetSquad(squadChars);

                if (packet.Banner.IsSet)
                {
                    IBanners? banners = _broker.GetInterface<IBanners>();
                    if (banners is not null)
                    {
                        try
                        {
                            banners.SetBanner(player, in packet.Banner);
                        }
                        finally
                        {
                            _broker.ReleaseInterface(ref banners);
                        }
                    }
                }

                _logManager.LogP(LogLevel.Info, nameof(BillingUdp), player, $"Player authenticated {packet.Result} with user id {packet.UserId}.");
            }
            else
            {
                result.DemoData = false;

                result.Code = packet.Result switch
                {
                    B2SUserLoginResult.NewUser => AuthCode.NewName,
                    B2SUserLoginResult.InvalidPw => AuthCode.BadPassword,
                    B2SUserLoginResult.Banned => AuthCode.LockedOut,
                    B2SUserLoginResult.NoNewConns => AuthCode.NoNewConn,
                    B2SUserLoginResult.BadUserName => AuthCode.BadName,
                    B2SUserLoginResult.ServerBusy => AuthCode.ServerBusy,
                    _ => AuthCode.NoPermission,
                };

                result.Authenticated = false;

                _logManager.LogP(LogLevel.Info, nameof(BillingUdp), player, $"Player rejected ({packet.Result} / {result.Code}).");
            }

            playerData.AuthRequest.Done();
            playerData.AuthRequest = null;
            _pendingAuths--;
        }

        /// <summary>
        /// Processes a request from the billing server to shut down (<see cref="B2SPacketType.ServerShutdown"/>)
        /// or recycle (<see cref="B2SPacketType.ServerRecycle"/>) the zone.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Subgame supports both, including with fix.dll. Subgame's billing packet handler shuts down the zone for 0x02,
        /// and recycles it for 0x04. Fix.dll puts its own billing packet handler in front of it, but passes these two through unchanged.
        /// </para>
        /// <para>
        /// The "Shutdown request from billing server ignored" and "Recycle request from billing server ignored" log messages
        /// don't mean otherwise. They come from fix.dll's filter on every UDP datagram that subgame receives.
        /// It drops a datagram from the billing server's IP (server.ini [Billing] IP) when its first byte is 0x02 or 0x04,
        /// and logs one of those messages (at most once every 10 seconds).
        /// That only matches the packet on its own, outside of the connection's reliable packets (00 03),
        /// which is what someone spoofing the billing server's IP would send.
        /// A billing server sends these in reliable packets, which start with 00, so they pass the filter and are handled.
        /// </para>
        /// <para>
        /// Likewise, only a request that was received reliably is acted upon here.
        /// </para>
        /// <para>
        /// A recycle is the same as <c>?recyclezone</c> or <c>?shutdown -r</c>: the server shuts down and exits with <see cref="ExitCode.Recycle"/>.
        /// It doesn't restart itself. That's up to whatever started it, such as the run-server script (scripts/startup),
        /// which restarts the server when it exits with that code. A zone that wasn't started with that script
        /// (or something else that does the same) just shuts down.
        /// </para>
        /// </remarks>
        /// <param name="exitCode"><see cref="ExitCode.None"/> to shut down, or <see cref="ExitCode.Recycle"/> to recycle.</param>
        /// <param name="flags">How the packet was received.</param>
        [ConfigHelp<bool>("Billing", "HonorRecycleRequests", ConfigScope.Global, Default = true,
            Description = "Whether to recycle when the billing server says to.")]
        [ConfigHelp<bool>("Billing", "HonorShutdownRequests", ConfigScope.Global, Default = true,
            Description = "Whether to shutdown when the billing server says to.")]
        private void ProcessServerShutdownOrRecycle(ExitCode exitCode, NetReceiveFlags flags)
        {
            string action;
            string honorKey;
            bool honorDefault;

            if (exitCode == ExitCode.Recycle)
            {
                action = "recycle";
                honorKey = "HonorRecycleRequests";
                honorDefault = BillingSettings.HonorRecycleRequests.Default;
            }
            else if (exitCode == ExitCode.None)
            {
                action = "shutdown";
                honorKey = "HonorShutdownRequests";
                honorDefault = BillingSettings.HonorShutdownRequests.Default;
            }
            else
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Unsupported exit code for shutdown or recycle (exitCode: {exitCode}).");
                return;
            }

            if ((flags & NetReceiveFlags.Reliable) == 0)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Ignored a {action} request from the billing server, since it wasn't received reliably.");
                return;
            }

            if (!_configManager.GetBool(_configManager.Global, "Billing", honorKey, honorDefault))
            {
                _logManager.LogM(LogLevel.Info, nameof(BillingUdp), $"Billing server requested a {action}, but honoring such requests is disabled (Billing:{honorKey}).");
                return;
            }

            _logManager.LogM(LogLevel.Info, nameof(BillingUdp), $"Received a {action} request from the billing server.");
            _mainloop.Quit(exitCode);
        }

        private void ProcessUserPrivateChat(Span<byte> data)
        {
            if (data.Length < B2S_UserPrivateChat.MinLength || data.Length > B2S_UserPrivateChat.MaxLength)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid {nameof(B2S_UserPrivateChat)} - length ({data.Length}).");
                return;
            }

            ref B2S_UserPrivateChat packet = ref MemoryMarshal.AsRef<B2S_UserPrivateChat>(data);

            if (packet.SubType != 2)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid {nameof(B2S_UserPrivateChat)} - SubType ({packet.SubType}).");
                return;
            }

            Span<byte> textBytes = B2S_UserPrivateChat.GetTextBytes(data);
            int index = textBytes.IndexOf((byte)0);
            if (index == -1)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid {nameof(B2S_UserPrivateChat)} - Text not null-terminated.");
                return;
            }

            textBytes = textBytes[..index];
            Span<char> text = stackalloc char[StringUtils.DefaultEncoding.GetCharCount(textBytes)];
            int decodedCharCount = StringUtils.DefaultEncoding.GetChars(textBytes, text);
            Debug.Assert(text.Length == decodedCharCount);

            if (text.Length >= 1 && text[0] == ':') // private message
            {
                ProcessRemotePrivateMessage((ChatSound)packet.Sound, text);
            }
            else // broadcast message
            {
                _chat.SendArenaMessage((Arena?)null, (ChatSound)packet.Sound, text);
            }


            void ProcessRemotePrivateMessage(ChatSound sound, ReadOnlySpan<char> text)
            {
                // Remote private messages should be in the format:
                // :recipient:(sender)>message
                // recipient can be a squad, in which case it begins with a #
                // if sender has )> in their name, then too bad, we take the first )>

                Span<Range> ranges = stackalloc Range[3];
                int numRanges = text.Split(ranges, ':', StringSplitOptions.None);
                if (numRanges != 3 || !text[ranges[0]].IsEmpty)
                    return;

                ReadOnlySpan<char> recipient = text[ranges[1]];
                if (recipient.IsEmpty)
                    return;

                bool isSquadRecipient = recipient[0] == '#';
                if (isSquadRecipient)
                {
                    recipient = recipient[1..];

                    if (recipient.IsEmpty || recipient.Length > Constants.MaxSquadNameLength)
                        return;
                }
                else if (recipient.Length > Constants.MaxPlayerNameLength)
                {
                    return;
                }

                ReadOnlySpan<char> remaining = text[ranges[2]];
                if (remaining.IsEmpty || remaining[0] != '(')
                    return;

                remaining = remaining[1..];
                numRanges = remaining.Split(ranges[..2], ")>", StringSplitOptions.None);
                if (numRanges != 2)
                    return;

                ReadOnlySpan<char> sender = remaining[ranges[0]];
                if (sender.IsEmpty)
                    return;

                ReadOnlySpan<char> message = remaining[ranges[1]];

                if (isSquadRecipient)
                {
                    // squad message
                    HashSet<Player> set = _objectPoolManager.PlayerSetPool.Get();

                    try
                    {
                        _playerData.Lock();

                        try
                        {
                            foreach (Player player in _playerData.Players)
                                if (MemoryExtensions.Equals(player.Squad, recipient, StringComparison.OrdinalIgnoreCase))
                                    set.Add(player);
                        }
                        finally
                        {
                            _playerData.Unlock();
                        }

                        if (set.Count == 0)
                            return;

                        _chat.SendRemotePrivMessage(set, sound, recipient, sender, message);
                    }
                    finally
                    {
                        _objectPoolManager.PlayerSetPool.Return(set);
                    }
                }
                else
                {
                    Player? player = _playerData.FindPlayer(recipient);
                    if (player is null)
                        return;

                    HashSet<Player> set = _objectPoolManager.PlayerSetPool.Get();

                    try
                    {
                        set.Add(player);
                        _chat.SendRemotePrivMessage(set, sound, null, sender, message);
                    }
                    finally
                    {
                        _objectPoolManager.PlayerSetPool.Return(set);
                    }
                }
            }
        }

        private void ProcessUserKickout(Span<byte> data)
        {
            if (data.Length < B2S_UserKickout.Length)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid {nameof(B2S_UserKickout)} packet length {data.Length}.");
                return;
            }

            ref B2S_UserKickout packet = ref MemoryMarshal.AsRef<B2S_UserKickout>(data);

            Player? player = GetPlayerByConnectionId(packet.ConnectionId);
            if (player is not null)
            {
                _playerData.KickPlayer(player);
                _logManager.LogP(LogLevel.Info, nameof(BillingUdp), player, $"Player kicked out by user database server ({packet.Reason}).");
            }
        }

        private void ProcessUserCommandChat(Span<byte> data)
        {
            if (data.Length < B2S_UserCommandChat.MinLength || data.Length > B2S_UserCommandChat.MaxLength)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid {nameof(B2S_UserCommandChat)} - length ({data.Length}).");
                return;
            }

            ref B2S_UserCommandChat packet = ref MemoryMarshal.AsRef<B2S_UserCommandChat>(data);

            Player? player = GetPlayerByConnectionId(packet.ConnectionId);
            if (player is null)
            {
                _logManager.LogM(LogLevel.Info, nameof(BillingUdp), $"Invalid {nameof(B2S_UserCommandChat)} - player not found (connection id {packet.ConnectionId}).");
                return;
            }

            Span<byte> textBytes = B2S_UserCommandChat.GetTextBytes(data);
            int index = textBytes.IndexOf((byte)0);
            if (index == -1)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid {nameof(B2S_UserCommandChat)} - Text not null-terminated.");
                return;
            }

            textBytes = textBytes[..index];
            Span<char> text = stackalloc char[StringUtils.DefaultEncoding.GetCharCount(textBytes)];
            int decodedByteCount = StringUtils.DefaultEncoding.GetChars(textBytes, text);
            Debug.Assert(text.Length == decodedByteCount);

            index = text.IndexOf('|'); // local and staff chats have a pipe appended
            if (index != -1 && text.Length > 3 && MemoryExtensions.Equals(text[..3], "$l$", StringComparison.Ordinal))
            {
                _chat.SendMessage(player, $"(local) {text[(index + 1)..]}");
            }
            else if (index != -1 && text.Length > 3 && MemoryExtensions.Equals(text[..3], "$s$", StringComparison.Ordinal))
            {
                _chat.SendMessage(player, $"(staff) {text[(index + 1)..]}");
            }
            else
            {
                _chat.SendMessage(player, text);
            }
        }

        private void ProcessUserChannelChat(Span<byte> data)
        {
            if (data.Length < B2S_UserChannelChat.MinLength || data.Length > B2S_UserChannelChat.MaxLength)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid {nameof(B2S_UserChannelChat)} - length ({data.Length}).");
                return;
            }

            ref B2S_UserChannelChat packet = ref MemoryMarshal.AsRef<B2S_UserChannelChat>(data);

            Player? player = GetPlayerByConnectionId(packet.ConnectionId);
            if (player is null)
            {
                _logManager.LogM(LogLevel.Info, nameof(BillingUdp), $"Invalid {nameof(B2S_UserChannelChat)} - player not found (connection id {packet.ConnectionId}).");
                return;
            }

            Span<byte> textBytes = B2S_UserChannelChat.GetTextBytes(data);
            int index = textBytes.IndexOf((byte)0);
            if (index == -1)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid {nameof(B2S_UserChannelChat)} - Text not null-terminated.");
                return;
            }

            textBytes = textBytes[..index];

            int numChars = StringUtils.DefaultEncoding.GetCharCount(textBytes);
            Span<char> messageBuffer = stackalloc char[4 + 1 + numChars]; // enough for channel (up to "s155") + ':' + text

            byte channel = packet.Channel;
            int charsWritten = 0;
            if (_cfgEnableIsometryCompatibility && channel > 100)
            {
                // Isometry distinguishes its own chat channels from a linked biller's chat channels by offsetting the linked channels by 100.
                // Shown as "s1:" rather than "1:", so a linked biller's channel is not mistaken for the player's Isometry channel 1,
                // and it reads as what the player types to answer on it (;s1;), which Isometry takes as that channel.
                channel -= 100;
                messageBuffer[charsWritten++] = 's';
            }

            if (!channel.TryFormat(messageBuffer[charsWritten..], out int numberChars))
                return;

            charsWritten += numberChars;
            messageBuffer[charsWritten++] = ':';
            Span<char> textBuffer = messageBuffer[charsWritten..];
            int decodedCharCount = StringUtils.DefaultEncoding.GetChars(textBytes, textBuffer);
            Debug.Assert(numChars == decodedCharCount);
            messageBuffer = messageBuffer[..(charsWritten + numChars)];

            HashSet<Player> set = _objectPoolManager.PlayerSetPool.Get();

            try
            {
                set.Add(player);
                _chat.SendAnyMessage(set, ChatMessageType.Chat, ChatSound.None, null, messageBuffer);
            }
            finally
            {
                _objectPoolManager.PlayerSetPool.Return(set);
            }
        }

        private void ProcessPlayerRestrictions(Span<byte> data)
        {
            if (data.Length < B2S_PlayerRestrictions.Length)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid {nameof(B2S_PlayerRestrictions)} - length ({data.Length}).");
                return;
            }

            ref B2S_PlayerRestrictions packet = ref MemoryMarshal.AsRef<B2S_PlayerRestrictions>(data);

            Player? player = GetPlayerByConnectionId(packet.ConnectionId);
            if (player is null)
            {
                _logManager.LogM(LogLevel.Info, nameof(BillingUdp), $"Invalid {nameof(B2S_PlayerRestrictions)} - player not found (connection id {packet.ConnectionId}).");
                return;
            }

            if (!player.TryGetExtraData(_pdKey, out PlayerData? playerData))
                return;

            // This is the whole set of restrictions on the player, already scoped for this zone, and not
            // a delta. So it replaces what was there rather than adding to it: one that has been lifted
            // or has expired simply arrives absent, and a player with none left arrives with an empty
            // set.
            BillingRestrictions previous = playerData.Restrictions;
            BillingRestrictions restrictions = packet.Restrictions;

            if (previous == restrictions)
                return;

            playerData.Restrictions = restrictions;
            _logManager.LogP(LogLevel.Info, nameof(BillingUdp), player, $"Restrictions from the user database server: {restrictions}.");

            // SilenceRemotePrivate and SilenceChat are deliberately not acted on. The billing server
            // drops that traffic itself, so enforcing them here as well would silence the wrong thing.

            BillingRestrictions shipLock = restrictions & ShipLockRestrictions;
            if (shipLock != BillingRestrictions.None)
            {
                // The advisor keeps a locked player out of a ship, but it cannot move one who is
                // already flying.
                ForceSpectator(player, shipLock);
            }

            // Nothing to do when a lock is lifted. The advisors read the mask that was just stored, so a
            // player released from a registration lock can enter a ship immediately, without
            // reconnecting. They are not put back into a ship they did not ask for.
        }

        private void ForceSpectator(Player player, BillingRestrictions shipLock)
        {
            Arena? arena = player.Arena;
            if (arena is null || player.Status != PlayerState.Playing || player.Ship == ShipType.Spec)
                return;

            IGame? game = _broker.GetInterface<IGame>();
            if (game is null)
            {
                _logManager.LogP(LogLevel.Warn, nameof(BillingUdp), player, $"Locked out of a ship by the user database server, but {nameof(IGame)} is not available to force spectator mode.");
                return;
            }

            try
            {
                game.SetShipAndFreq(player, ShipType.Spec, arena.SpecFreq);
            }
            finally
            {
                _broker.ReleaseInterface(ref game);
            }

            // Deliberately not the wording an arena ship lock uses, which says the same thing for a
            // different reason and can be lifted by zone staff.
            _chat.SendMessage(player, $"You have been moved to spectator mode. {GetShipLockMessage(shipLock)}");
        }

        [ConfigHelp<bool>("Billing", "HonorScoreResetRequests", ConfigScope.Global, Default = true,
            Description = "Whether to reset scores when the billing server says it is time to.")]
        [ConfigHelp("Billing", "ScoreResetArenaGroups", ConfigScope.Global, Default = Constants.ArenaGroup_Public,
            Description = "Which arena group(s) to affect when honoring a billing server score reset request.")]
        private void ProcessScoreReset(Span<byte> data)
        {
            if (data.Length < B2S_ScoreReset.Length)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid {nameof(B2S_ScoreReset)} - length ({data.Length}).");
                return;
            }

            ref B2S_ScoreReset packet = ref MemoryMarshal.AsRef<B2S_ScoreReset>(data);
            if (packet.ScoreId != -packet.ScoreIdNegative)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid {nameof(B2S_ScoreReset)} - ScoreId mismatch ({packet.ScoreId}/{packet.ScoreIdNegative}).");
                return;
            }

            if (_configManager.GetBool(_configManager.Global, "Billing", "HonorScoreResetRequests", BillingSettings.HonorScoreResetRequests.Default))
            {
                IPersistExecutor? persistExecutor = _broker.GetInterface<IPersistExecutor>();

                if (persistExecutor is not null)
                {
                    try
                    {
                        string? arenaGroups = _configManager.GetStr(_configManager.Global, "Billing", "ScoreResetArenaGroups");
                        arenaGroups ??= BillingSettings.ScoreResetArenaGroups.Default; // null only, white-space means none

                        ReadOnlySpan<char> arenaGroupsSpan = arenaGroups;
                        foreach (Range range in arenaGroupsSpan.SplitAny(", \t"))
                        {
                            ReadOnlySpan<char> token = arenaGroupsSpan[range].Trim();
                            if (token.IsEmpty)
                                continue;

                            persistExecutor.EndInterval(PersistInterval.Reset, token.ToString());
                            _logManager.LogM(LogLevel.Info, nameof(BillingUdp), $"Billing server requested a score reset, resetting scores of arena group '{token}'.");
                        }
                    }
                    finally
                    {
                        _broker.ReleaseInterface(ref persistExecutor);
                    }
                }
                else
                {
                    _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), "Billing server requested score reset, but the IPersistExecutor interface is not available.");
                }
            }
            else
            {
                _logManager.LogM(LogLevel.Info, nameof(BillingUdp), "Billing server requested score reset, but honoring such requests is disabled (Billing:HonorScoreResetRequests).");
            }
        }

        private void ProcessUserPacket(Span<byte> data)
        {
            if (data.Length < B2S_UserPacketHeader.Length)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid B2S UserPacket - length ({data.Length}).");
                return;
            }

            ref readonly B2S_UserPacketHeader header = ref MemoryMarshal.AsRef<B2S_UserPacketHeader>(data[..B2S_UserPacketHeader.Length]);

            ReadOnlySpan<byte> dataBytes = data[B2S_UserPacketHeader.Length..];
            if (dataBytes.IsEmpty)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid B2S UserPacket - length ({data.Length}).");
                return;
            }

            if (header.ConnectionId == -1)
            {
                // Send to all players not allowed.
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), "B2S UserPacket filtered (target all).");
                return;
            }

            Player? player = GetPlayerByConnectionId(header.ConnectionId);
            if (player is null)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"B2S UserPacket unknown connection id ({header.ConnectionId}).");
                return;
            }

            // Only allow S2CPacketType.LoginText for banned players to get the ban text,
            // and S2CPacketType.Chat when Billing:RelayChatPackets is on (any chat type, e.g. a red warning).
            if (dataBytes[0] == (byte)S2CPacketType.LoginText)
            {
                _network.SendToOne(player, dataBytes, NetSendFlags.Reliable);
            }
            else if (dataBytes[0] == (byte)S2CPacketType.Chat && _cfgRelayChatPackets)
            {
                if (IsValidChatPacket(dataBytes))
                    _network.SendToOne(player, dataBytes, NetSendFlags.Reliable);
                else
                    _logManager.LogP(LogLevel.Warn, nameof(BillingUdp), player, $"B2S UserPacket filtered (invalid chat packet, length {dataBytes.Length}).");
            }
            else
            {
                _logManager.LogP(LogLevel.Warn, nameof(BillingUdp), player, $"B2S UserPacket filtered (type: 0x{dataBytes[0]:X2}).");
            }
        }

        /// <summary>
        /// Whether a chat packet from the billing server is safe to pass to the client: within a chat packet's
        /// length limits, with its message null-terminated.
        /// </summary>
        private static bool IsValidChatPacket(ReadOnlySpan<byte> packet)
        {
            if (packet.Length < ChatPacket.MinLength || packet.Length > ChatPacket.MaxLength)
                return false;

            return packet[ChatPacket.HeaderLength..].IndexOf((byte)0) != -1;
        }

        private void ProcessBillingIdentity(Span<byte> data)
        {
            if (data.Length < 1)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid B2S BillingIdentity - length ({data.Length}).");
                return;
            }

            data = data[1..];

            // NOTE: The _lock is already held before calling into this method.

            int length = data.Length;
            if (_identity is null || length > _identity.Length)
            {
                _identity = new byte[length];
            }

            data.CopyTo(_identity);
            _identityLength = length;
        }

        private void ProcessUserMulticastChannelChat(Span<byte> data)
        {
            int length = data.Length;
            if (length < B2S_UserMulticastChannelChatHeader.Length)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid B2S UserMulticastChannelChat - length ({length}).");
                return;
            }

            // Header
            ref readonly B2S_UserMulticastChannelChatHeader header = ref MemoryMarshal.AsRef<B2S_UserMulticastChannelChatHeader>(data[..B2S_UserMulticastChannelChatHeader.Length]);
            if (header.Count < 1)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid B2S UserMulticastChannelChat - {header.Count} recipients.");
                return;
            }

            data = data[B2S_UserMulticastChannelChatHeader.Length..];

            // Recipients
            int recipientsLength = header.Count * MulticastChannelChatRecipient.Length;
            if (data.Length < recipientsLength + 1) // +1 for at least one byte of text
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), $"Invalid B2S UserMulticastChannelChat - length ({length}) for {header.Count} recipients.");
                return;
            }

            ReadOnlySpan<MulticastChannelChatRecipient> recipients = MemoryMarshal.Cast<byte, MulticastChannelChatRecipient>(data[..recipientsLength]);
            Debug.Assert(header.Count == recipients.Length);

            data = data[recipientsLength..];

            // Text
            int index = data.IndexOf((byte)0);
            if (index == -1)
            {
                _logManager.LogM(LogLevel.Warn, nameof(BillingUdp), "Invalid B2S UserMulticastChannelChat - Text not null-terminated.");
                return;
            }

            data = data[..index];
            if (data.Length > ChatPacket.MaxMessageBytes - 1)
            {
                data = data[..(ChatPacket.MaxMessageBytes - 1)];
            }

            Span<char> text = stackalloc char[StringUtils.DefaultEncoding.GetCharCount(data)];
            int decodedCharCount = StringUtils.DefaultEncoding.GetChars(data, text);
            Debug.Assert(text.Length == decodedCharCount);

            HashSet<Player> set = _objectPoolManager.PlayerSetPool.Get();
            StringBuilder sb = _objectPoolManager.StringBuilderPool.Get();

            try
            {
                for (int i = 0; i < recipients.Length; i++)
                {
                    ref readonly MulticastChannelChatRecipient recipient = ref recipients[i];

                    Player? player = GetPlayerByConnectionId(recipient.ConnectionId);
                    if (player is null)
                        continue;

                    set.Clear();
                    set.Add(player);

                    byte channel = recipient.Channel;
                    bool linkedBillerChannel = _cfgEnableIsometryCompatibility && channel > 100;
                    if (linkedBillerChannel)
                    {
                        // Isometry distinguishes its own chat channels from a linked biller's chat channels by offsetting the linked channels by 100.
                        // Shown as "s1:" rather than "1:" — see ProcessUserChannelChat.
                        channel -= 100;
                    }

                    sb.Clear();
                    sb.Append($"{(linkedBillerChannel ? "s" : "")}{channel}:{text}");

                    _chat.SendAnyMessage(set, ChatMessageType.Chat, ChatSound.None, null, sb);
                }
            }
            finally
            {
                _objectPoolManager.PlayerSetPool.Return(set);
                _objectPoolManager.StringBuilderPool.Return(sb);
            }
        }

        #endregion

        private class PlayerData : IResettable
        {
            /// <summary>
            /// The connection ID the billing server knows the player by. See <see cref="_connectionIdToPlayer"/>.
            /// </summary>
            /// <remarks>
            /// Given out when the player's login is sent to the billing server, and kept while the player is in the zone,
            /// including when the connection to the billing server is lost, since it's how the player's session is asked for back.
            /// Always set when <see cref="IsKnownToBiller"/> is <see langword="true"/>.
            /// </remarks>
            public int? ConnectionId;

            public uint BillingUserId;
            public TimeSpan Usage;
            public bool IsKnownToBiller;

            /// <summary>
            /// Whether the player was let in without being authenticated, with a ^ in front of their
            /// name, because there was no billing server or fallback to say who they are.
            /// </summary>
            public bool IsUnauthenticated;

            public bool HasDemographics;
            public IAuthRequest? AuthRequest;
            public DateTime? FirstLogin;
            public PlayerScore? LoadedScore;
            public PlayerScore? SavedScore;

            /// <summary>
            /// The player's name as the billing server gave it when they logged in, which is what it
            /// is to be given back when asking for the session to be restored.
            /// </summary>
            public B2S_UserLogin.NameInlineArray BillerName;

            /// <summary>
            /// Where the player is in having their session restored.
            /// </summary>
            public ReattachState Reattach;

            private int restrictions;

            /// <summary>
            /// The restrictions the billing server has placed on the player.
            /// </summary>
            /// <remarks>
            /// Written on the mainloop, where the billing server's packets are handled, but read from
            /// an arena's own thread when a ship change is handled there. A whole set is written at
            /// once and read at once, so the only thing needed is for a write to become visible to the
            /// other thread.
            /// </remarks>
            public BillingRestrictions Restrictions
            {
                get => (BillingRestrictions)Volatile.Read(ref restrictions);
                set => Volatile.Write(ref restrictions, (int)value);
            }

            bool IResettable.TryReset()
            {
                ConnectionId = null;
                BillingUserId = 0;
                Usage = TimeSpan.Zero;
                IsKnownToBiller = false;
                IsUnauthenticated = false;
                HasDemographics = false;
                AuthRequest = null;
                FirstLogin = null;
                LoadedScore = null;
                SavedScore = null;
                BillerName = default;
                Reattach = ReattachState.None;
                Restrictions = BillingRestrictions.None;
                return true;
            }
        }

        /// <summary>
        /// Where a player is in having their billing server session restored after the connection was lost.
        /// </summary>
        private enum ReattachState
        {
            /// <summary>
            /// There is no session to ask the billing server for.
            /// </summary>
            None,

            /// <summary>
            /// The player was logged in through the billing server when the connection was lost.
            /// </summary>
            Held,

            /// <summary>
            /// The billing server is being asked, or is about to be.
            /// </summary>
            Pending,

            /// <summary>
            /// The billing server was asked and did not answer in time. It may yet.
            /// </summary>
            TimedOut,
        }

        /// <summary>
        /// Where the module is in restoring sessions on the current connection to the billing server.
        /// </summary>
        private enum ReattachPhase
        {
            /// <summary>
            /// Not restoring sessions: it is turned off, the billing server does not support it, or there is no connection.
            /// </summary>
            None,

            /// <summary>
            /// Waiting for the billing server to say whether it supports it.
            /// </summary>
            AwaitingCapabilities,

            /// <summary>
            /// Asking the billing server for sessions.
            /// </summary>
            Running,

            /// <summary>
            /// The billing server has been told that the zone is done asking.
            /// </summary>
            Ended,
        }

        private enum BillingState
        {
            NoSocket,
            Connecting,
            WaitLogin,
            LoggedIn,
            Retry,
            LoginFailed,
            Disabled,
        }
    }
}
