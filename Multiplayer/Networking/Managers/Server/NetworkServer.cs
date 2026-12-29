using DV;
using DV.Customization;
using DV.Customization.Paint;
using DV.Garages;
using DV.InventorySystem;
using DV.LocoRestoration;
using DV.Logic.Job;
using DV.Shops;
using DV.Scenarios.Common;
using DV.ServicePenalty;
using DV.ThingTypes;
using DV.Utils;
using DV.WeatherSystem;
using Humanizer;
using LiteNetLib;
using LiteNetLib.Utils;
using MPAPI.Interfaces.Packets;
using MPAPI.Types;
using Multiplayer.API;
using Multiplayer.Components.Networking;
using Multiplayer.Components.Networking.Jobs;
using Multiplayer.Components.Networking.Train;
using Multiplayer.Components.Networking.World;
using Multiplayer.ModCompatibility;
using Multiplayer.Models;
using Multiplayer.Networking.Data;
using Multiplayer.Networking.Data.Items;
using Multiplayer.Networking.Data.Jobs;
using Multiplayer.Networking.Data.Player;
using Multiplayer.Networking.Data.RPCs;
using Multiplayer.Networking.Data.Train;
using Multiplayer.Networking.Data.World;
using Multiplayer.Networking.Packets.Clientbound;
using Multiplayer.Networking.Packets.Clientbound.Jobs;
using Multiplayer.Networking.Packets.Clientbound.Player;
using Multiplayer.Networking.Packets.Clientbound.SaveGame;
using Multiplayer.Networking.Packets.Clientbound.Train;
using Multiplayer.Networking.Packets.Clientbound.World;
using Multiplayer.Networking.Packets.Common;
using Multiplayer.Networking.Packets.Common.PlayerModel;
using Multiplayer.Networking.Packets.Common.Train;
using Multiplayer.Networking.Packets.Serverbound;
using Multiplayer.Networking.Packets.Serverbound.Jobs;
using Multiplayer.Networking.Packets.Serverbound.Train;
using Multiplayer.Networking.Packets.Unconnected;
using Multiplayer.Networking.TransportLayers;
using Multiplayer.Patches.Jobs;
using Multiplayer.Patches.MainMenu;
using Multiplayer.Patches.World;
using Multiplayer.Utils;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using UnityEngine;

namespace Multiplayer.Networking.Managers.Server;

public class NetworkServer : NetworkManager
{
    private const int WEATHER_UPDATE_INTERVAL = 30; //seconds
    private const int HIGH_PING_LOG_INTERVAL = 60; //only log high ping once every 60 seconds per player

    public Action<ServerPlayer> PlayerConnected;
    public Action<ServerPlayer> PlayerDisconnected;
    public Action<ServerPlayer> PlayerReady;
    protected override string LogPrefix => "[Server]";

    private readonly Queue<ITransportPeer> joinQueue = new();   //Queue for players attempting to join while server is loading

    private readonly Dictionary<byte, ServerPlayer> serverPlayers = [];             //player Id to ServerPlayer mapping
    private readonly Dictionary<byte, ITransportPeer> peers = [];                   //player Id to peer mapping
    private readonly Dictionary<ITransportPeer, ServerPlayer> peerToPlayer = [];    //peer to ServerPlayer mapping
    public readonly Dictionary<byte, ServerPlayerWrapper> PlayerWrapperCache = []; //cache for ServerPlayers for API use

    private LobbyServerManager lobbyServerManager;
    public readonly bool IsSinglePlayer;
    public LobbyServerData ServerData;
    public RerailController rerailController;

    private bool fastTravelAdvancesTime;

    public IReadOnlyCollection<ServerPlayer> ServerPlayers => serverPlayers.Values;
    public IReadOnlyCollection<ServerPlayerWrapper> ServerPlayerWrappers => PlayerWrapperCache.Values;
    public int PlayerCount => ServerPlayers.Count;

    private ITransportPeer _selfPeer;
    public ITransportPeer SelfPeer
    {
        get
        {
            if (_selfPeer != null)
                return _selfPeer;

            peers.TryGetValue(SelfId, out _selfPeer);
            return _selfPeer;
        }
    }

    public byte SelfId => NetworkLifecycle.Instance.Client?.PlayerId ?? 0;

    public readonly IDifficulty Difficulty;
    private bool IsLoaded;

    private readonly ChatManager _chatManager = new();
    public ChatManager ChatManager => _chatManager;

    private uint lastTick;

    public NetworkServer(IDifficulty difficulty, Settings settings, bool singlePlayer, LobbyServerData serverData) : base(settings)
    {
        Log($"Server created for {(singlePlayer ? "single player" : "multiplayer")} game");

        IsSinglePlayer = singlePlayer;
        ServerData = serverData;
        Difficulty = difficulty;

        fastTravelAdvancesTime = settings.FastTravelAdvancesTime;
        TimeAdvancePatch.FastTravelAdvancesTime = fastTravelAdvancesTime;
    }

    public override void OnSettingsUpdated(Settings settings)
    {
        if (settings.FastTravelAdvancesTime != fastTravelAdvancesTime)
        {
            fastTravelAdvancesTime = settings.FastTravelAdvancesTime;
            TimeAdvancePatch.FastTravelAdvancesTime = fastTravelAdvancesTime;
            SendGameParams(Globals.G.GameParams);
        }
    }

    public override bool Start(int port)
    {
        Log($"Starting server...");

        //setup paint theme lookup cache
        PaintThemeLookup.Instance.CheckInstance();

        WorldStreamingInit.LoadingFinished += OnLoaded;

        //Try to get our static IPv6 Address we will need this for IPv6 NAT punching to be reliable
        if (IPAddress.TryParse(LobbyServerManager.GetStaticIPv6Address(), out IPAddress ipv6Address))
        {
            //start the connection, IPv4 messages can come from anywhere, IPv6 messages need to specifically come from the static IPv6
            return base.Start(IPAddress.Any, ipv6Address, port);
        }

        //we're not running IPv6, start as normal
        return base.Start(port);
    }

    public override void Stop()
    {
        Log($"Stopping server...");
        WorldStreamingInit.LoadingFinished -= OnLoaded;

        if (GlobalShopController.Instance != null)
            GlobalShopController.Instance.GlobalShopDataChanged -= OnGlobalShopDataChanged;

        if (lobbyServerManager != null)
        {
            lobbyServerManager.RemoveFromLobbyServer();
            UnityEngine.Object.Destroy(lobbyServerManager);
        }

        //Alert all clients (except host)
        var packet = WritePacket(new ClientboundDisconnectPacket());
        foreach (var peer in peers.Values)
        {
            if (peer != SelfPeer)
                peer?.Disconnect(packet);
        }

        //Reset player ID pool
        foreach (var player in serverPlayers.Values)
            player.Dispose();

        NetworkLifecycle.Instance.OnTick -= OnTick;

        base.Stop();
    }

    protected override void Subscribe()
    {
        // Client management
        netPacketProcessor.SubscribeReusable<ServerboundClientLoginPacket, IConnectionRequest>(OnServerboundClientLoginPacket);
        netPacketProcessor.SubscribeReusable<CommonChatPacket, ITransportPeer>(OnCommonChatPacket);
        netPacketProcessor.SubscribeReusable<UnconnectedPingPacket, IPEndPoint>(OnUnconnectedPingPacket);


        // World sync
        netPacketProcessor.SubscribeReusable<ServerboundLoadStateUpdatePacket, ITransportPeer>(OnServerboundLoadStateUpdatePacket);
        netPacketProcessor.SubscribeReusable<ServerboundTimeAdvancePacket, ITransportPeer>(OnServerboundTimeAdvancePacket);

        netPacketProcessor.SubscribeReusable<CommonChangeJunctionPacket, ITransportPeer>(OnCommonChangeJunctionPacket);
        netPacketProcessor.SubscribeReusable<CommonRotateTurntablePacket, ITransportPeer>(OnCommonRotateTurntablePacket);

        netPacketProcessor.SubscribeReusable<CommonPitStopInteractionPacket, ITransportPeer>(OnCommonPitStopInteractionPacket);
        netPacketProcessor.SubscribeNetSerializable<CommonPitStopPlugInteractionPacket, ITransportPeer>(OnCommonPitStopPlugInteractionPacket);

        netPacketProcessor.SubscribeReusable<CommonCashRegisterWithModulesActionPacket, ITransportPeer>(OnCommonCashRegisterWithModulesActionPacket);
        netPacketProcessor.SubscribeReusable<ServerboundPlayerInventoryPacket, ITransportPeer>(OnServerboundPlayerInventoryPacket);
        netPacketProcessor.SubscribeReusable<ServerboundMoneyStashPacket, ITransportPeer>(OnServerboundMoneyStashPacket);
        netPacketProcessor.SubscribeReusable<ServerboundInventoryStorePacket, ITransportPeer>(OnServerboundInventoryStorePacket);
        netPacketProcessor.SubscribeReusable<ServerboundInventoryRemovePacket, ITransportPeer>(OnServerboundInventoryRemovePacket);

        netPacketProcessor.SubscribeReusable<CommonGenericSwitchStatePacket, ITransportPeer>(OnCommonGenericSwitchStatePacket);


        // Player
        netPacketProcessor.SubscribeReusable<ServerboundPlayerPositionPacket, ITransportPeer>(OnServerboundPlayerPositionPacket);
        netPacketProcessor.SubscribeReusable<ServerboundLicensePurchaseRequestPacket, ITransportPeer>(OnServerboundLicensePurchaseRequestPacket);
        netPacketProcessor.SubscribeReusable<ServerboundPlayerPreferenceUpdatePacket, ITransportPeer>(OnServerboundPlayerPreferenceUpdatePacket);
        netPacketProcessor.SubscribeReusable<CommonModelChangePacket, ITransportPeer>(OnCommonModelChangePacket);
        netPacketProcessor.SubscribeReusable<CommonModelRequestPacket, ITransportPeer>(OnCommonModelRequestPacket);
        netPacketProcessor.SubscribeReusable<CommonModelMetadataPacket, ITransportPeer>(OnCommonModelMetadataPacket);
        netPacketProcessor.SubscribeReusable<CommonModelBeginTransferPacket, ITransportPeer>(OnCommonModelBeginTransferPacket);
        netPacketProcessor.SubscribeReusable<CommonModelChunkPacket, ITransportPeer>(OnCommonModelChunkPacket);


        // Train
        netPacketProcessor.SubscribeReusable<ServerboundTrainSyncRequestPacket>(OnServerboundTrainSyncRequestPacket);
        netPacketProcessor.SubscribeReusable<ServerboundTenderCoalPacket, ITransportPeer>(OnServerboundTenderCoalPacket);
        netPacketProcessor.SubscribeReusable<CommonTrainPortsPacket, ITransportPeer>(OnCommonTrainPortsPacket);
        netPacketProcessor.SubscribeReusable<CommonTrainFusesPacket, ITransportPeer>(OnCommonTrainFusesPacket);
        netPacketProcessor.SubscribeReusable<CommonPaintThemePacket, ITransportPeer>(OnCommonPaintThemePacket);

        // Train Interaction
        netPacketProcessor.SubscribeReusable<ServerboundTrainControlAuthorityPacket, ITransportPeer>(OnServerboundTrainControlAuthorityPacket);
        netPacketProcessor.SubscribeReusable<CommonCouplerInteractionPacket, ITransportPeer>(OnCommonCouplerInteractionPacket);
        netPacketProcessor.SubscribeReusable<CommonTrainUncouplePacket, ITransportPeer>(OnCommonTrainUncouplePacket);
        netPacketProcessor.SubscribeReusable<CommonHoseConnectedPacket, ITransportPeer>(OnCommonHoseConnectedPacket);
        netPacketProcessor.SubscribeReusable<CommonHoseDisconnectedPacket, ITransportPeer>(OnCommonHoseDisconnectedPacket);
        netPacketProcessor.SubscribeReusable<CommonMuConnectedPacket, ITransportPeer>(OnCommonMuConnectedPacket);
        netPacketProcessor.SubscribeReusable<CommonMuDisconnectedPacket, ITransportPeer>(OnCommonMuDisconnectedPacket);
        netPacketProcessor.SubscribeReusable<CommonCockFiddlePacket, ITransportPeer>(OnCommonCockFiddlePacket);
        netPacketProcessor.SubscribeReusable<CommonBrakeCylinderReleasePacket, ITransportPeer>(OnCommonBrakeCylinderReleasePacket);
        netPacketProcessor.SubscribeReusable<CommonHandbrakePositionPacket, ITransportPeer>(OnCommonHandbrakePositionPacket);
        netPacketProcessor.SubscribeReusable<ServerboundAddCoalPacket, ITransportPeer>(OnServerboundAddCoalPacket);
        netPacketProcessor.SubscribeReusable<ServerboundFireboxIgnitePacket, ITransportPeer>(OnServerboundFireboxIgnitePacket);

        netPacketProcessor.SubscribeReusable<ServerboundTrainDeleteRequestPacket, ITransportPeer>(OnServerboundTrainDeleteRequestPacket);
        netPacketProcessor.SubscribeReusable<ServerboundTrainRerailRequestPacket, ITransportPeer>(OnServerboundTrainRerailRequestPacket);
        netPacketProcessor.SubscribeReusable<ServerboundTrainSpawnRequestPacket, ITransportPeer>(OnServerboundTrainSpawnRequestPacket);
        netPacketProcessor.SubscribeReusable<ServerboundWorkTrainRequestPacket, ITransportPeer>(OnServerboundWorkTrainRequestPacket);


        // Jobs
        netPacketProcessor.SubscribeReusable<ServerboundJobValidateRequestPacket, ITransportPeer>(OnServerboundJobValidateRequestPacket);
        netPacketProcessor.SubscribeReusable<ServerboundJobsRequestPacket, ITransportPeer>(OnServerboundJobsRequestPacket);
        netPacketProcessor.SubscribeReusable<ServerboundWarehouseMachineControllerRequestPacket, ITransportPeer>(OnServerboundWarehouseMachineControllerRequestPacket);

        // Items
        netPacketProcessor.SubscribeNetSerializable<CommonItemChangePacket, ITransportPeer>(OnCommonItemChangePacket);
    }

    //allow mods to register their own packets
    public void RegisterExternalPacket<T>(ServerPacketHandler<T> handler) where T : class, IPacket, new()
    {
        netPacketProcessor.SubscribeReusable<T, ITransportPeer>((packet, peer) =>
        {
            var serverPlayer = TryGetServerPlayer(peer, out var player) ? GetWrapper(player) : null;
            handler(packet, serverPlayer);
        });
    }

    public void RegisterExternalSerializablePacket<T>(ServerPacketHandler<T> handler) where T : class, ISerializablePacket, new()
    {
        netPacketProcessor.SubscribeNetSerializable<ExternalSerializablePacketWrapper<T>, ITransportPeer>((wrapper, peer) =>
        {
            var serverPlayer = TryGetServerPlayer(peer, out var player) ? new ServerPlayerWrapper(player) : null;
            handler(wrapper.Packet, serverPlayer);
        },
        () => new ExternalSerializablePacketWrapper<T>()
        );
    }

    private void OnLoaded()
    {
        if (!IsSinglePlayer)
        {
            lobbyServerManager = NetworkLifecycle.Instance.GetOrAddComponent<LobbyServerManager>();
        }

        Log($"Server loaded, processing {joinQueue.Count} queued players");
        IsLoaded = true;

        //We should initialise object here for dedicated servers, rather than relying on the existance of a client
        NetworkedPitStopStation.InitialisePitStops();
        NetworkedCashRegisterWithModules.InitialiseCashRegisters();

        if (GlobalShopController.Instance != null)
            GlobalShopController.Instance.GlobalShopDataChanged += OnGlobalShopDataChanged;

        while (joinQueue.Count > 0)
        {
            ITransportPeer peer = joinQueue.Dequeue();

            // Assuming the `peer.ConnectionState` property exists and is being checked
            if (peer.ConnectionState.Equals(TransportConnectionState.Connected))
            {
                System.Console.WriteLine("Connection is established.");
                OnServerboundLoadStateUpdatePacket(new ServerboundLoadStateUpdatePacket { LoadState = PlayerLoadingState.ReadyForWorldState }, peer);
            }
            else
            {
                System.Console.WriteLine("Connection is not established.");
            }
        }

        lastTick = NetworkLifecycle.Instance.Tick;
        NetworkLifecycle.Instance.OnTick += OnTick;
    }

    private void OnTick(uint tick)
    {
        if (!IsLoaded)
            return;

        if ((NetworkLifecycle.Instance.Tick - lastTick) > NetworkLifecycle.TICK_RATE * WEATHER_UPDATE_INTERVAL)
        {
            SendWeatherState();
            lastTick = NetworkLifecycle.Instance.Tick;
        }

        if (shopStockDirty)
        {
            shopStockDirty = false;
            SendShopStock();
        }
    }

    private bool shopStockDirty;

    private void OnGlobalShopDataChanged()
    {
        //Coalesce multi-item purchases into a single stock broadcast on the next tick
        shopStockDirty = true;
    }

    public bool TryGetServerPlayer(ITransportPeer peer, out ServerPlayer player)
    {
        return peerToPlayer.TryGetValue(peer, out player);
    }

    public bool TryGetServerPlayer(byte playerId, out ServerPlayer player)
    {
        return serverPlayers.TryGetValue(playerId, out player);
    }

    public ServerPlayerWrapper GetWrapper(ServerPlayer serverPlayer)
    {
        if (!PlayerWrapperCache.TryGetValue(serverPlayer.PlayerId, out var wrapper))
        {
            wrapper = new ServerPlayerWrapper(serverPlayer);
            PlayerWrapperCache[serverPlayer.PlayerId] = wrapper;
        }
        return wrapper;
    }

    #region Net Events

    public override void OnPeerConnected(ITransportPeer peer)
    {
        LogDebug(() => $"OnPeerConnected({peer.Id})");
    }

    public override void OnPeerDisconnected(ITransportPeer peer, DisconnectReason disconnectReason)
    {
        LogDebug(() => $"OnPeerDisconnected({peer.Id})");
        if (!peerToPlayer.TryGetValue(peer, out ServerPlayer player))
            LogWarning($"Peer {peer.GetType()}, peerId: {peer.Id} disconnected but no player found");
        else
            Log($"Player {player?.Username} disconnected: {disconnectReason}");

        // Record where they left off before they stop being a known player
        Components.SaveGame.NetworkedSaveGameManager.Instance.Server_RememberPlacement(player);

        if (WorldStreamingInit.isLoaded)
            SaveGameManager.Instance.UpdateInternalData();

        serverPlayers.Remove(player.PlayerId);
        peers.Remove(player.PlayerId);
        peerToPlayer.Remove(peer);

        SendPacketToAll
        (
            new ClientboundPlayerDisconnectPacket
            {
                PlayerId = player.PlayerId
            },
            DeliveryMethod.ReliableUnordered,
            PlayerLoadingState.Complete
        );

        Multiplayer.PlayerModelRegistry.CancelTransfers(peer);

        PlayerDisconnected?.Invoke(player);

        player?.Dispose();
    }

    public override void OnNetworkLatencyUpdate(ITransportPeer peer, int latency)
    {
        if (!TryGetServerPlayer(peer, out var player))
            return;

        ClientboundPingUpdatePacket clientboundPingUpdatePacket = new()
        {
            PlayerId = player.PlayerId,
            Ping = latency
        };

        SendPacketToAll(clientboundPingUpdatePacket, DeliveryMethod.ReliableUnordered, PlayerLoadingState.None, peer);

        if (latency > LATENCY_FLAG)
        {
            if ((NetworkLifecycle.Instance.Tick - player.LastHighPingTickLogged) > NetworkLifecycle.TICK_RATE * HIGH_PING_LOG_INTERVAL)
            {
                LogWarning($"High Ping Detected! Player: \"{player.Username}\", ping: {latency}ms");
                player.LastHighPingTickLogged = NetworkLifecycle.Instance.Tick;
            }
        }

        // Ensure we don't send a TickSync packet to ourselves
        if (peer == SelfPeer)
            return;

        SendPacket(peer, new ClientboundTickSyncPacket
        {
            ServerTick = NetworkLifecycle.Instance.Tick
        }, DeliveryMethod.ReliableUnordered);
    }

    public override void OnConnectionRequest(NetDataReader requestData, IConnectionRequest request)
    {
        LogDebug(() => $"NetworkServer OnConnectionRequest");
        netPacketProcessor.ReadAllPackets(requestData, request);
    }

    #endregion

    #region Packet Senders

    private void SendPacketToAll<T>(T packet, DeliveryMethod deliveryMethod, PlayerLoadingState minimumLoadState, bool excludeSelf = false) where T : class, new()
    {
        NetDataWriter writer = WritePacket(packet);
        foreach (var peer in peers.Values)
        {
            if (excludeSelf && peer == SelfPeer)
                continue;

            peer?.Send(writer, deliveryMethod);
        }
    }

    private void SendPacketToAll<T>(T packet, DeliveryMethod deliveryMethod, PlayerLoadingState minimumLoadState, ITransportPeer excludePeer, bool excludeSelf = false) where T : class, new()
    {
        NetDataWriter writer = WritePacket(packet);
        foreach (var peer in peers.Values)
        {
            if (peer == excludePeer || (excludeSelf && peer == SelfPeer))
                continue;

            if (TryGetServerPlayer(peer, out var player) && player.LoadingState < minimumLoadState)
                continue;

            peer?.Send(writer, deliveryMethod);
        }
    }

    private void SendNetSerializablePacketToAll<T>(T packet, DeliveryMethod deliveryMethod, bool excludeSelf = false) where T : INetSerializable, new()
    {
        NetDataWriter writer = WriteNetSerializablePacket(packet);
        foreach (var peer in peers.Values)
        {
            if (excludeSelf && peer == SelfPeer)
                continue;

            peer?.Send(writer, deliveryMethod);
        }
    }

    private void SendNetSerializablePacketToAll<T>(T packet, DeliveryMethod deliveryMethod, ITransportPeer excludePeer, bool excludeSelf = false) where T : INetSerializable, new()
    {
        NetDataWriter writer = WriteNetSerializablePacket(packet);
        foreach (var peer in peers.Values)
        {
            if (peer == excludePeer || (excludeSelf && peer == SelfPeer))
                continue;
            peer?.Send(writer, deliveryMethod);
        }
    }

    #region Mod Packets
    public void SendExternalPacketToAll<T>(T packet, bool reliable, bool excludeSelf = false) where T : class, IPacket, new()
    {
        var deliveryMethod = reliable ? DeliveryMethod.ReliableUnordered : DeliveryMethod.Unreliable;
        SendPacketToAll(packet, deliveryMethod, PlayerLoadingState.None, excludeSelf);
    }

    public void SendExternalPacketToAll<T>(T packet, bool reliable, ITransportPeer excludePeer, bool excludeSelf = false) where T : class, IPacket, new()
    {
        var deliveryMethod = reliable ? DeliveryMethod.ReliableUnordered : DeliveryMethod.Unreliable;

        if (excludePeer == null)
            SendPacketToAll(packet, deliveryMethod, PlayerLoadingState.None, excludeSelf);
        else
            SendPacketToAll(packet, deliveryMethod, PlayerLoadingState.None, excludePeer, excludeSelf);
    }

    public void SendExternalSerializablePacketToAll<T>(T packet, bool reliable, bool excludeSelf = false) where T : class, ISerializablePacket, new()
    {
        var deliveryMethod = reliable ? DeliveryMethod.ReliableUnordered : DeliveryMethod.Unreliable;
        var wrapper = new ExternalSerializablePacketWrapper<T> { Packet = packet };
        SendNetSerializablePacketToAll(wrapper, deliveryMethod, excludeSelf);
    }

    public void SendExternalSerializablePacketToAll<T>(T packet, bool reliable, ITransportPeer excludePeer, bool excludeSelf = false) where T : class, ISerializablePacket, new()
    {
        var deliveryMethod = reliable ? DeliveryMethod.ReliableUnordered : DeliveryMethod.Unreliable;
        var wrapper = new ExternalSerializablePacketWrapper<T> { Packet = packet };

        if (excludePeer == null)
            SendNetSerializablePacketToAll(wrapper, deliveryMethod, excludeSelf);
        else
            SendNetSerializablePacketToAll(wrapper, deliveryMethod, excludePeer, excludeSelf);
    }

    public void SendExternalPacketToPlayer<T>(T packet, ITransportPeer peer, bool reliable) where T : class, IPacket, new()
    {
        var deliveryMethod = reliable ? DeliveryMethod.ReliableUnordered : DeliveryMethod.Unreliable;
        SendPacket(peer, packet, deliveryMethod);
    }

    public void SendExternalSerializablePacketToPlayer<T>(T packet, ITransportPeer peer, bool reliable) where T : class, ISerializablePacket, new()
    {
        var deliveryMethod = reliable ? DeliveryMethod.ReliableUnordered : DeliveryMethod.Unreliable;
        var wrapper = new ExternalSerializablePacketWrapper<T> { Packet = packet };

        SendNetSerializablePacket(peer, wrapper, deliveryMethod);
    }

    #endregion

    public void SendRpcResponse(uint ticketId, IRpcResponse response, ITransportPeer peer)
    {
        SendNetSerializablePacket
        (
            peer,
            new ClientboundRpcResponsePacket
            {
                TicketId = ticketId,
                Response = response
            },
            DeliveryMethod.ReliableOrdered
        );
    }

    public void KickPlayer(ServerPlayer player)
    {
        if (player == null || player.Peer == null)
            return;

        player.Peer.Disconnect(WritePacket(new ClientboundDisconnectPacket { Kicked = true }));
    }

    public void SendGameParams(GameParams gameParams)
    {
        var packet = ClientboundGameParamsPacket.FromGameParams(gameParams);
        packet.FastTravelAdvancesTime = fastTravelAdvancesTime;
        SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForGameData, excludeSelf: true);
    }

    public void SendCharacterRequest(ITransportPeer peer, string characterId, string SHA256Hash)
    {
        var packet = new CommonModelRequestPacket
        {
            CharacterId = characterId,
            SHA256Hash = SHA256Hash
        };
        SendPacket(peer, packet, DeliveryMethod.ReliableOrdered);
    }

    public void SendWeatherState(ITransportPeer peer = null)
    {
        var packet = WeatherDriver.Instance.GetSaveData(Globals.G.GameParams.WeatherEditorAlwaysAllowed).ToObject<ClientboundWeatherPacket>();

        if (peer != null)
            SendPacket(peer, packet, DeliveryMethod.ReliableOrdered);
        else
            SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForWorldState, excludeSelf: true);
    }

    public void SendSpawnTrainset(List<TrainCar> set, bool autoCouple, bool sendToAll, ITransportPeer sendTo = null)
    {

        LogDebug(() =>
        {
            StringBuilder sb = new();

            sb.Append($"SendSpawnTrainSet() Sending trainset {set?.FirstOrDefault()?.GetNetId()} with {set?.Count} cars");

            TrainCar[] noNetId = set?.Where(car => car.GetNetId() == 0).ToArray();

            if (noNetId.Length > 0)
                sb.AppendLine($"Erroneous cars!: {string.Join(", ", noNetId.Select(car => $"{{{car?.ID}, {car?.CarGUID}, {car.logicCar != null}}}"))}");

            return sb.ToString();

        });

        var packet = ClientboundSpawnTrainSetPacket.FromTrainSet(set, autoCouple);

        if (!sendToAll)
        {
            if (sendTo == null)
                LogError($"SendSpawnTrainSet() Trying to send to null peer!");
            else
                SendPacket(sendTo, packet, DeliveryMethod.ReliableOrdered);
        }
        else
            SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, SelfPeer);
    }

    public void SendDestroyTrainCar(NetworkedTrainCar netTrainCar, ITransportPeer peer = null)
    {
        //ushort netID = trainCar.GetNetId();
        Log($"Sending DestroyTrainCarPacket for [{netTrainCar.CurrentID} {netTrainCar.NetId}]");

        if (netTrainCar.NetId == 0)
        {
            LogWarning($"SendDestroyTrainCar failed. [{netTrainCar.CurrentID} {netTrainCar.NetId}]");
            return;
        }

        var packet = new ClientboundDestroyTrainCarPacket { NetId = netTrainCar.NetId };

        if (peer == null)
            SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, SelfPeer);
        else
            SendPacket(peer, packet, DeliveryMethod.ReliableOrdered);
    }

    public void SendTrainsetPhysicsUpdate(ClientboundTrainsetPhysicsPacket packet, bool reliable)
    {
        //LogDebug(() => $"Sending Physics packet for netId: {packet.FirstNetId}, tick: {packet.Tick}");
        SendPacketToAll(packet, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable, PlayerLoadingState.ReadyForTrainSets, SelfPeer);
    }

    public void SendBrakeState(ushort netId, float mainReservoirPressure, float brakePipePressure, float brakeCylinderPressure, float overheatPercent, float overheatReductionFactor, float temperature)
    {
        SendPacketToAll(new ClientboundBrakeStateUpdatePacket
        {
            NetId = netId,
            MainReservoirPressure = mainReservoirPressure,
            BrakePipePressure = brakePipePressure,
            BrakeCylinderPressure = brakeCylinderPressure,
            OverheatPercent = overheatPercent,
            OverheatReductionFactor = overheatReductionFactor,
            Temperature = temperature
        }, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, SelfPeer);

        //LogDebug(()=> $"Sending Brake Pressures netId {netId}: {mainReservoirPressure}, {independentPipePressure}, {brakePipePressure}, {brakeCylinderPressure}");
    }

    public void SendCargoState(NetworkedTrainCar netTraincar, bool isLoading, byte cargoModelIndex)
    {
        Car logicCar = netTraincar?.TrainCar?.logicCar;

        //LogDebug(() => $"SendCargoState({netTraincar?.CurrentID}, isLoading: {isLoading}, cargoModelIndex: {cargoModelIndex}), logicCar: {logicCar?.ID}, WareHouseMachineID: {logicCar.CargoOriginWarehouse?.ID}, warehouse track: {logicCar.CargoOriginWarehouse?.WarehouseTrack?.ID}");

        Log($"Sending Cargo State for {netTraincar?.CurrentID}, isLoading: {isLoading}, cargoModelIndex: {cargoModelIndex}");

        if (logicCar == null)
        {
            LogWarning($"Attempted to send cargo state for {netTraincar?.CurrentID}, but logic car does not exist!");
            return;
        }

        CargoType cargoTypeV1 = isLoading ? logicCar.CurrentCargoTypeInCar : logicCar.LastUnloadedCargoType;

        CargoTypeLookup.Instance.TryGetNetId(cargoTypeV1, out uint cargoType);

        ushort netMachineId = 0;
        if (logicCar.CargoOriginWarehouse != null)
        {
            if (!WarehouseMachineLookup.TryGetNetId(logicCar.CargoOriginWarehouse, out netMachineId))
            {
                Log($"Attempting to send cargo state for {netTraincar.CurrentID}, for warehouse machine at track {logicCar.CargoOriginWarehouse?.WarehouseTrack?.ID}, but Warehouse Machine was not found");
                return;
            }
        }

        SendPacketToAll(new ClientboundCargoStatePacket
        {
            NetId = netTraincar.NetId,
            IsLoading = isLoading,
            CargoTypeNetId = cargoType,
            CargoAmount = logicCar.LoadedCargoAmount,
            CargoHealth = netTraincar.TrainCar.CargoDamage.HealthPercentage,
            CargoModelIndex = cargoModelIndex,
            WarehouseMachineNetId = netMachineId,
        }, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, SelfPeer);
    }

    public void SendPaintThemeChange(NetworkedTrainCar netTraincar, TrainCarPaint.Target targetArea, uint themeNetId, ServerPlayer sendToPlayer = null)
    {
        var packet = new CommonPaintThemePacket
        {
            NetId = netTraincar.NetId,
            TargetArea = targetArea,
            PaintThemeId = themeNetId
        };

        Log($"Sending paint theme change for {netTraincar.CurrentID}");

        if (sendToPlayer != null)
            SendPacket(sendToPlayer.Peer, packet, DeliveryMethod.ReliableUnordered);
        else
            SendPacketToAll(packet, DeliveryMethod.ReliableUnordered, PlayerLoadingState.ReadyForTrainSets, true);
    }

    public void SendRestorationStateChange(ushort netId, LocoRestorationController.RestorationState newState, ushort[] transportCars)
    {
        var packet = new ClientboundRestorationStateChangePacket
        {
            NetId = netId,
            NewState = newState,
            TransportCarNetIds = transportCars
        };

        Log($"Sending restoration state change for {netId}, new state: {newState}, transport cars count: {transportCars?.Count() ?? 0}");

        SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForItems, true);
    }

    public void SendWarehouseControllerUpdate(ushort netId, bool isLoading, ushort jobNetId, ushort carNetId, uint cargoTypeNetId, WarehouseMachineController.TextPreset preset)
    {
        LogDebug(() => $"SendWarehouseControllerUpdate({netId}, {isLoading}, {jobNetId}, {carNetId}, {cargoTypeNetId}, {preset})");

        SendPacketToAll(new ClientboundWarehouseControllerUpdatePacket()
        {
            NetId = netId,
            IsLoading = isLoading,
            JobNetId = jobNetId,
            CarNetId = carNetId,
            CargoTypeNetId = cargoTypeNetId,
            Preset = (ushort)preset,
        },
        DeliveryMethod.Sequenced, PlayerLoadingState.ReadyForJobs, SelfPeer);
    }

    public void SendCargoHealthUpdate(ushort netId, float currentHealth)
    {
        SendPacketToAll(new ClientboundCargoHealthUpdatePacket
        {
            NetId = netId,
            CargoHealth = currentHealth,
        }, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, SelfPeer);
    }

    public void SendCarHealthUpdate(ushort netId, TrainCarHealthData health)
    {

        //LogDebug(() => $"Sending Car Health Update for netId {netId}: BodyHP: {health.BodyHP}, WheelsHP: {health.WheelsHP}, MechanicalPT: {health.MechanicalPT}, ElectricalPT: {health.ElectricalPT}, WindowsBroken: {health.WindowsBroken}");

        SendPacketToAll(new ClientboundCarHealthUpdatePacket
        {
            NetId = netId,
            Health = health
        }, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, SelfPeer);
    }

    public void SendRerailTrainCar(ushort netId, ushort rerailTrack, Vector3 worldPos, Vector3 forward)
    {
        SendPacketToAll(new ClientboundRerailTrainPacket
        {
            NetId = netId,
            TrackId = rerailTrack,
            Position = worldPos,
            Forward = forward
        }, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, SelfPeer);
    }

    public void SendMoveTrainCarToTrack(ushort netId, ushort destinationTrack, Vector3 worldPos, Vector3 forward, bool isTeleporting)
    {
        LogDebug(() => $"SendMoveTrainCarToTrack({netId}, {destinationTrack}, {worldPos}, {forward}, {isTeleporting})");
        SendPacketToAll
        (
            new ClientboundMoveTrainPacket
            {
                NetId = netId,
                TrackId = destinationTrack,
                Position = worldPos,
                Forward = forward,
                IsTeleporting = isTeleporting
            }, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, true
        );
    }

    public void SendWindowsBroken(ushort netId, Vector3 forceDirection)
    {
        SendPacketToAll
        (
            new ClientboundWindowsBrokenPacket
            {
                NetId = netId,
                ForceDirection = forceDirection
            }, DeliveryMethod.ReliableUnordered, PlayerLoadingState.ReadyForTrainSets, SelfPeer
        );
    }

    public void SendWindowsRepaired(ushort netId)
    {
        SendPacketToAll
        (
            new ClientboundWindowsRepairedPacket
            {
                NetId = netId
            },
            DeliveryMethod.ReliableUnordered,
            PlayerLoadingState.ReadyForTrainSets,
            excludeSelf: true
        );
    }

    public void SendMoney(float amount)
    {
        SendPacketToAll
        (
            new ClientboundMoneyPacket
            {
                Amount = amount
            },
            DeliveryMethod.ReliableUnordered,
            PlayerLoadingState.ReadyForWorldState,
            excludeSelf: true
        );
    }

    public void SendLicense(string id, bool isJobLicense)
    {
        SendPacketToAll
        (
            new ClientboundLicenseAcquiredPacket
            {
                Id = id,
                IsJobLicense = isJobLicense
            },
            DeliveryMethod.ReliableUnordered,
            PlayerLoadingState.ReadyForWorldState,
            excludeSelf: true
        );
    }

    public void SendGarage(string id)
    {
        SendPacketToAll
        (
            new ClientboundGarageUnlockPacket
            {
                Id = id
            },
            DeliveryMethod.ReliableUnordered,
            PlayerLoadingState.ReadyForWorldState,
            excludeSelf: true
        );
    }

    public void SendDebtStatus(bool hasDebt)
    {
        SendPacketToAll
        (
            new ClientboundDebtStatusPacket
            {
                HasDebt = hasDebt
            }, DeliveryMethod.ReliableUnordered,
            PlayerLoadingState.ReadyForWorldState,
            SelfPeer
        );
    }

    public void SendPlayerPreferencesUpdate(ServerPlayer player, Dictionary<PlayerPreference, string> preferences)
    {
        Log($"Sending player preferences update for '{player.Username}'");

        var packet = new ClientboundPlayerPreferencesUpdatePacket
        {
            PlayerId = player.PlayerId,
            PreferenceKeys = Array.ConvertAll(preferences.Keys.ToArray(), item => (byte)item),
            PreferenceValues = preferences.Values.ToArray()
        };

        SendPacketToAll(packet, DeliveryMethod.ReliableUnordered, PlayerLoadingState.Complete);
    }

    public void SendTrainUncouple(Coupler coupler, bool playAudio, bool dueToBrokenCouple, bool viaChainInteraction)
    {
        ushort couplerNetId = coupler.train.GetNetId();

        if (couplerNetId == 0)
        {
            LogWarning($"SendTrainUncouple failed. Coupler: {coupler.name} {couplerNetId}");
            return;
        }

        LogDebug(() => $"SendTrainUncouple({coupler.train.ID}, {coupler.isFrontCoupler}, {dueToBrokenCouple}, {viaChainInteraction})");

        SendPacketToAll(
            new CommonTrainUncouplePacket
            {
                NetId = couplerNetId,
                IsFrontCoupler = coupler.isFrontCoupler,
                PlayAudio = playAudio,
                ViaChainInteraction = viaChainInteraction,
                DueToBrokenCouple = dueToBrokenCouple,
            },
            DeliveryMethod.ReliableOrdered,
            PlayerLoadingState.ReadyForTrainSets,
            excludeSelf: true
        );
    }

    public void SendHoseDisconnected(Coupler coupler, bool playAudio)
    {
        ushort couplerNetId = coupler.train.GetNetId();

        if (couplerNetId == 0)
        {
            LogWarning($"SendHoseDisconnected failed. Coupler: {coupler.name} {couplerNetId}");
            return;
        }

        LogDebug(() => $"SendHoseDisconnected({coupler.train.ID}, {coupler.isFrontCoupler}, {playAudio})");

        SendPacketToAll
        (
            new CommonHoseDisconnectedPacket
            {
                NetId = couplerNetId,
                IsFront = coupler.isFrontCoupler,
                PlayAudio = playAudio
            },
            DeliveryMethod.ReliableOrdered,
            PlayerLoadingState.ReadyForTrainSets,
            excludeSelf: true
        );
    }

    public void SendCockState(ushort netId, Coupler coupler, bool isOpen)
    {
        SendPacketToAll
        (
            new CommonCockFiddlePacket
            {
                NetId = netId,
                IsFront = coupler.isFrontCoupler,
                IsOpen = isOpen
            },
            DeliveryMethod.ReliableOrdered,
            PlayerLoadingState.ReadyForTrainSets,
            true
        );
    }

    public void SendAbsoluteCouplingStatus(TrainCar trainCar, ushort netId)
    {
        LogDebug(() => $"SendAbsoluteCouplingStatus({trainCar.ID})");

        bool frontMu = false;
        bool rearMu = false;

        if (trainCar.IsMultipleUnit)
        {
            frontMu = trainCar.muModule.frontCable.IsConnected;
            rearMu = trainCar.muModule.rearCable.IsConnected;
        }

        SendPacketToAll
            (
                new ClientboudCouplingStatePacket
                {
                    NetId = netId,
                    FrontCouplingData = CouplingData.From(trainCar.frontCoupler),
                    RearCouplingData = CouplingData.From(trainCar.rearCoupler),
                    FronMuConnected = frontMu,
                    RearMuConnected = rearMu
                },
                DeliveryMethod.ReliableOrdered,
                PlayerLoadingState.ReadyForTrainSets,
                true
            );
    }

    public void SendTrainControlAuthorityUpdate(ushort netId, uint portNetId, ControlAuthorityState state, ServerPlayer sendToPlayer = null, ServerPlayer excludePlayer = null)
    {
        var packet = new ClientboundTrainControlAuthorityUpdatePacket
        {
            NetId = netId,
            PortNetId = portNetId,
            State = state
        };

        if (sendToPlayer == null)
            if (excludePlayer == null)
                SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, excludeSelf: false);
            else
                SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, excludePlayer.Peer, false);
        else
            SendPacket(sendToPlayer.Peer, packet, DeliveryMethod.ReliableOrdered);
    }

    public void SendJobsCreatePacket(NetworkedStationController networkedStation, NetworkedJob[] jobs, ITransportPeer peer = null)
    {
        Log($"Sending JobsCreatePacket for stationNetId {networkedStation.NetId} with {jobs.Count()} jobs");

        var packet = ClientboundJobsCreatePacket.FromNetworkedJobs(networkedStation, jobs);

        if (peer == null)
            SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForJobs, excludeSelf: true);
        else
            SendPacket(peer, packet, DeliveryMethod.ReliableOrdered);
    }

    public void SendJobsUpdatePacket(uint stationNetId, NetworkedJob[] jobs)
    {
        Multiplayer.Log($"Sending JobsUpdatePacket for stationNetId {stationNetId} with {jobs.Count()} jobs");
        SendPacketToAll(ClientboundJobsUpdatePacket.FromNetworkedJobs(stationNetId, jobs), DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForJobs, excludeSelf: true);
    }

    public void SendTaskUpdate(ushort jobNetId, ushort taskNetId, TaskState newState, float taskStartTime, float taskFinishTime)
    {
        NetworkedJob.TryGetJob(jobNetId, out var job);
        Multiplayer.Log($"Sending TaskUpdate for taskNetId {taskNetId}, in job {job.ID} newState {newState}");
        SendPacketToAll
        (
            new ClientboundTaskUpdatePacket
            {
                JobNetId = jobNetId,
                TaskNetId = taskNetId,
                NewState = newState,
                TaskStartTime = taskStartTime,
                TaskFinishTime = taskFinishTime,
                TaskStateUpdate = true
            },
            DeliveryMethod.ReliableOrdered,
            PlayerLoadingState.ReadyForJobs,
            excludeSelf: true
        );
    }

    public void SendTaskDestTrackUpdate(ushort jobNetId, ushort taskNetId, Track newDestTrack)
    {
        Multiplayer.Log($"Sending TaskDestTrackUpdate for taskNetId {taskNetId}, new track is {newDestTrack.ID}");
        SendPacketToAll
        (
            new ClientboundTaskUpdatePacket
            {
                JobNetId = jobNetId,
                TaskNetId = taskNetId,
                DestTrackId = newDestTrack.RailTrack().Networked().NetId,
                ReplaceDestTrack = true
            },
            DeliveryMethod.ReliableOrdered,
            PlayerLoadingState.ReadyForJobs,
            excludeSelf: true
        );
    }

    public void SendTaskCarUpdate(ushort jobNetId, ushort taskNetId, ushort carNetId)
    {
        Multiplayer.Log($"Sending TaskCarUpdate for taskNetId {taskNetId}, car netId is {carNetId}");
        SendPacketToAll
        (
            new ClientboundTaskUpdatePacket
            {
                JobNetId = jobNetId,
                TaskNetId = taskNetId,
                CarNetID = carNetId,
                ReplaceCar = true
            },
            DeliveryMethod.ReliableOrdered,
            PlayerLoadingState.ReadyForJobs,
            excludeSelf: true
        );
    }

    public void SendItemsChangePacket(List<ItemUpdateData> items, ServerPlayer player)
    {
        Log($"Sending SendItemsChangePacket with {items.Count()} items to {player.Username}");

        if (player.Peer != null && player.Peer != SelfPeer)
        {
            SendNetSerializablePacket(player.Peer, new CommonItemChangePacket { Items = items },
                DeliveryMethod.ReliableOrdered);
        }
    }

    public void SendPitStopBulkDataPacket(ushort netId, int carCount, int carIndex, int faucetNotch, LocoResourceModuleData[] stationData, PitStopPlugData[] plugData, ServerPlayer player)
    {
        LogDebug(() => $"SendPitStopBulkDataPacket({netId}, {carCount}, {carIndex}, {faucetNotch}, {stationData.Count()}, {plugData.Count()}, {player})");

        var packet = new ClientboundPitStopBulkUpdatePacket
        {
            NetId = netId,
            CarCount = carCount,
            CarSelection = carIndex,
            FaucetNotch = faucetNotch,
            ResourceData = stationData,
            PlugData = plugData,
        };

        if (player.Peer != SelfPeer)
            SendPacket(player.Peer, packet, DeliveryMethod.ReliableOrdered);
    }

    public void SendPitStopInteractionPacket(ServerPlayer player, CommonPitStopInteractionPacket packet)
    {
        LogDebug(() => $"SendPitStopInteractionPacket({player.Username}, {packet.NetId})");

        SendPacket(player.Peer, packet, DeliveryMethod.ReliableOrdered);
    }

    public void SendPitStopPlugInteractionPacket(ServerPlayer player, CommonPitStopPlugInteractionPacket packet)
    {
        LogDebug(() => $"SendPitStopPlugInteractionPacket({packet.NetId}, {packet.InteractionType}, {packet.PlayerId}, {packet.Position}, {packet.Rotation}, {packet.TrainCarNetId}, {packet.SocketIndex}, {packet.YankForce}, {packet.YankMode})");
        SendNetSerializablePacket(player.Peer, packet, DeliveryMethod.ReliableOrdered);
    }

    public void SendSharedInventory(ushort[] entryIds, string[] prefabNames, string[] states, ServerPlayer player)
    {
        SendPacket(player.Peer, new ClientboundSharedInventoryPacket
        {
            EntryIds = entryIds,
            PrefabNames = prefabNames,
            States = states
        }, DeliveryMethod.ReliableOrdered);
    }

    public void SendSharedInventoryChange(ushort entryId, string prefabName, bool added, string state, ushort originItemNetId = 0)
    {
        SendPacketToAll(new ClientboundSharedInventoryChangePacket
        {
            EntryId = entryId,
            PrefabName = prefabName,
            Added = added,
            State = state ?? string.Empty,
            OriginItemNetId = originItemNetId
        }, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForItems, true);
    }

    public void SendCashRegisterAction(CommonCashRegisterWithModulesActionPacket packet, ServerPlayer[] players = null)
    {
        if (players == null)
            SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForWorldState, true);
        else
            foreach (var player in players)
                SendPacket(player.Peer, packet, DeliveryMethod.ReliableOrdered);
    }

    public void SendShopStock(ITransportPeer peer = null)
    {
        if (GlobalShopController.Instance == null)
            return;

        var shopItems = GlobalShopController.Instance.shopItemsData;
        var packet = new ClientboundShopStockPacket
        {
            PrefabNames = shopItems.Select(item => item.item.ItemPrefabName).ToArray(),
            PurchasedCounts = shopItems.Select(item => item.purchasedItems).ToArray(),
            AllowedCounts = shopItems.Select(item => item.allowedToHaveAmount).ToArray()
        };

        if (peer == null)
            SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForItems, true);
        else
            SendPacket(peer, packet, DeliveryMethod.ReliableOrdered);
    }

    public void SendGenericSwitchState(uint netId, bool isOn, ServerPlayer player = null)
    {
        var packet = new CommonGenericSwitchStatePacket
        {
            NetId = netId,
            IsOn = isOn
        };

        if (player != null)
            SendPacket(player.Peer, packet, DeliveryMethod.ReliableOrdered);
        else
            SendPacketToAll(packet, deliveryMethod: DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForWorldState, true);
    }

    public void SendChat(string message, ServerPlayer exclude = null)
    {
        var packet = new CommonChatPacket
        {
            message = message
        };

        if (exclude != null)
            SendPacketToAll(packet, DeliveryMethod.ReliableUnordered, PlayerLoadingState.Complete, exclude.Peer);
        else
            SendPacketToAll(packet, DeliveryMethod.ReliableUnordered, PlayerLoadingState.Complete);
    }

    public void SendWhisper(string message, ServerPlayer recipient)
    {
        if (!string.IsNullOrEmpty(message) && recipient != null && recipient.Peer != null)
        {
            NetworkLifecycle.Instance.Server.SendPacket
            (
                recipient.Peer,
                new CommonChatPacket
                {
                    message = message
                },
                DeliveryMethod.ReliableUnordered
            );
        }
    }

    #endregion

    #region Listeners

    private void OnServerboundClientLoginPacket(ServerboundClientLoginPacket packet, IConnectionRequest request)
    {
        Log($"Received login request from {packet.Username}{(Multiplayer.Settings.LogIps ? $" at {request.RemoteEndPoint.Address}" : "")}");

        LogDebug(() => $"OnServerboundClientLoginPacket from {packet.Username}");

        // clean up username - remove leading/trailing white space, swap spaces for underscores and truncate
        packet.Username = packet.Username.Trim().Replace(' ', '_').Truncate(Settings.MAX_USERNAME_LENGTH);
        string overrideUsername = packet.Username;

        // ensure the username is unique
        int uniqueName = ServerPlayers.Where(player => player.OriginalUsername.ToLower() == packet.Username.ToLower()).Count();

        if (uniqueName > 0)
        {
            overrideUsername += uniqueName;
        }

        Guid guid;
        try
        {
            guid = new Guid(packet.Guid);
        }
        catch (ArgumentException)
        {
            // This can only happen if the sent GUID is tampered with, in which case, we aren't worried about showing a message.
            Log($"Invalid GUID from {packet.Username}{(Multiplayer.Settings.LogIps ? $" at {request.RemoteEndPoint.Address}" : "")}");
            request.Reject();
            return;
        }

        Log($"Processing login packet for {packet.Username} ({guid}){(Multiplayer.Settings.LogIps ? $" at {request.RemoteEndPoint.Address}" : "")}");

        if (Multiplayer.Settings.Password != packet.Password)
        {
            LogWarning("Denied login due to invalid password!");
            ClientboundLoginResponsePacket denyPacket = new()
            {
                ReasonKey = Locale.DISCONN_REASON__INVALID_PASSWORD_KEY
            };
            request.Reject(WritePacket(denyPacket));
            return;
        }

        if (packet.BuildVersion != MainMenuControllerPatch.MenuProvider.BuildVersionString)
        {
            LogWarning($"Denied login to incorrect game version! Got: {packet.BuildVersion}, expected: {MainMenuControllerPatch.MenuProvider.BuildVersionString}");
            ClientboundLoginResponsePacket denyPacket = new()
            {
                ReasonKey = Locale.DISCONN_REASON__GAME_VERSION_KEY,
                ReasonArgs = [MainMenuControllerPatch.MenuProvider.BuildVersionString, packet.BuildVersion.ToString()]
            };
            request.Reject(WritePacket(denyPacket));
            return;
        }

        if (PlayerCount >= Multiplayer.Settings.MaxPlayers || IsSinglePlayer && PlayerCount >= 1)
        {
            LogWarning("Denied login due to server being full!");
            ClientboundLoginResponsePacket denyPacket = new()
            {
                ReasonKey = Locale.DISCONN_REASON__FULL_SERVER_KEY
            };
            request.Reject(WritePacket(denyPacket));
            return;
        }

        var validation = ModCompatibilityManager.Instance.ValidateClientMods(packet.Mods);
        if (!validation.IsValid)
        {

            LogWarning($"Denied login due to mod mismatch! {validation.Missing.Count} missing, {validation.Extra.Count} extra");
            LogDebug(() =>
            {
                StringBuilder sb = new("Mod mis-match:");
                sb.AppendLine("Server Mods:");
                foreach (ModInfo mod in ModCompatibilityManager.Instance.GetLocalMods())
                    sb.AppendLine($"\t{mod.Id} {mod.Version}, Status: {ModCompatibilityManager.Instance.GetCompatibility(mod)}");

                sb.AppendLine("\r\nClient Mods:");
                foreach (ModInfo mod in packet.Mods)
                    sb.AppendLine($"\t{mod.Id} {mod.Version}, Status (if known): {ModCompatibilityManager.Instance.GetCompatibility(mod)}");

                sb.AppendLine("\r\nMissing Mods:");
                foreach (ModInfo mod in validation.Missing)
                    sb.AppendLine($"\t{mod.Id} {mod.Version}, Status: {ModCompatibilityManager.Instance.GetCompatibility(mod)}");

                sb.AppendLine("\r\nExtra Mods:");
                foreach (ModInfo mod in validation.Extra)
                    sb.AppendLine($"\t{mod.Id} {mod.Version}, Status (if known): {ModCompatibilityManager.Instance.GetCompatibility(mod)}");

                return sb.ToString();
            });

            ClientboundLoginResponsePacket denyPacket = new()
            {
                ReasonKey = Locale.DISCONN_REASON__MODS_KEY,
                Missing = validation.Missing.ToArray(),
                Extra = validation.Extra.ToArray(),
            };
            request.Reject(WritePacket(denyPacket));
            return;
        }

        // Unpause physics
        if (AppUtil.Instance.IsTimePaused)
            AppUtil.Instance.RequestSystemOnValueChanged(0.0f);

        ITransportPeer peer = request.Accept();

        ServerPlayer serverPlayer = new
        (
            peer,
            overrideUsername,
            packet.Username,
            guid,
            packet.CharacterId,
            packet.CharacterSHA256,
            packet.IsVR
        );

        serverPlayers.Add(serverPlayer.PlayerId, serverPlayer);
        peerToPlayer.Add(peer, serverPlayer);

        ClientboundLoginResponsePacket acceptPacket = new()
        {
            Accepted = true,
            PlayerId = serverPlayer.PlayerId,
            OverrideUsername = serverPlayer.OriginalUsername == serverPlayer.Username ? string.Empty : overrideUsername,
        };

        SendPacket(peer, acceptPacket, DeliveryMethod.ReliableUnordered);

        if (!Multiplayer.PlayerModelRegistry.TryGetModelById(out _, packet.CharacterId, packet.CharacterSHA256) && !string.IsNullOrEmpty(packet.CharacterSHA256))
            SendCharacterRequest(peer, packet.CharacterId, packet.CharacterSHA256);
    }

    private void OnServerboundLoadStateUpdatePacket(ServerboundLoadStateUpdatePacket packet, ITransportPeer peer)
    {
        LogDebug(() => $"OnServerboundLoadStateUpdatePacket from peerId: {peer.Id}, loadState: {packet.LoadState}");
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
        {
            LogError($"Load state update received for {peer.GetType()}, peerId: {peer.Id}, but ServerPlayer not found");
            peer.Disconnect();
            return;
        }

        if (player.LoadingState >= packet.LoadState)
        {
            LogWarning($"Player {player.Username} reported load state {packet.LoadState}, but is currently at load state {player.LoadingState}!");
            KickPlayer(player);
            return;
        }

        switch (packet.LoadState)
        {
            case PlayerLoadingState.None:
                LogWarning($"Player {player.Username} sent unexpected state: {packet.LoadState}");

                break;

            case PlayerLoadingState.ReadyForGameData:
                Log($"Player {player.Username} is ready for game data");

                PlayerConnected?.Invoke(player);

                var gameParamsPacket = ClientboundGameParamsPacket.FromGameParams(Globals.G.GameParams);
                gameParamsPacket.FastTravelAdvancesTime = fastTravelAdvancesTime;

                SendPacket(peer, gameParamsPacket, DeliveryMethod.ReliableOrdered);
                SendPacket(peer, ClientboundSaveGameDataPacket.CreatePacket(player), DeliveryMethod.ReliableOrdered);

                break;


            case PlayerLoadingState.ReadyForPlayerModels:
                Log($"Player {player.Username} is ready for player models");

                List<Tuple<string, string>> customModels = [];
                long totalSize = 0;
                foreach (ServerPlayer otherPlayer in ServerPlayers)
                {
                    if (player.PlayerId == otherPlayer.PlayerId)
                        continue;

                    if (!string.IsNullOrEmpty(otherPlayer.CharacterSHA256))
                    {
                        Multiplayer.PlayerModelRegistry.TryGetModelById(out var model, otherPlayer.CharacterId, otherPlayer.CharacterSHA256);
                        if (File.Exists(model?.SourcePath))
                        {
                            long modelSize = new FileInfo(model.SourcePath).Length;
                            if (modelSize < PlayerModelRegistry.MAX_BUNDLE_SIZE_BYTES)
                            {
                                totalSize += modelSize;
                                customModels.Add(new Tuple<string, string>(otherPlayer.CharacterId, otherPlayer.CharacterSHA256));
                            }
                        }
                    }
                }

                if (customModels.Count > 0)
                {
                    string[] charIds = customModels.Select(m => m.Item1).ToArray();
                    string[] charSHA256s = customModels.Select(m => m.Item2).ToArray();
                    SendPacket(peer, new ClientboundCustomModelList
                    {
                        Ids = charIds,
                        SHA256s = charSHA256s,
                        TotalSize = totalSize
                    }, DeliveryMethod.ReliableOrdered);
                }

                break;

            case PlayerLoadingState.ReadyForWorldState:
                if (!IsLoaded)
                {
                    Log($"Player {player.Username} is ready but server is still loading, adding to the queue");

                    joinQueue.Enqueue(peer);
                    SendPacket(peer, new ClientboundServerLoadingPacket(), DeliveryMethod.ReliableOrdered);

                    return;
                }
                else
                {
                    Log($"Player {player.Username} is ready for world state");
                }

                // Unpause physics
                if (AppUtil.Instance.IsTimePaused)
                    AppUtil.Instance.RequestSystemOnValueChanged(0.0f);

                // Allow the player to receive packets
                peers.Add(player.PlayerId, peer);

                if (NetworkLifecycle.Instance.IsHost(player))
                {
                    Log($"Server loaded. Triggering loading screen removal");
                    packet.LoadState = PlayerLoadingState.Complete;
                    break;
                }

                // Send weather state
                SendWeatherState(peer);

                // Send junctions and turntables
                SendPacket(peer, new ClientboundRailwayStatePacket
                {
                    SelectedJunctionBranches = NetworkedJunction.IndexedJunctions.Select(j => j.Junction.selectedBranch).ToArray(),
                    TurntableRotations = NetworkedTurntable.IndexedTurntables.Select(j => j.TurntableRailTrack.currentYRotation).ToArray()
                }, DeliveryMethod.ReliableOrdered);

                // Send generic switch states
                foreach (var genericSwitch in NetworkedGenericSwitch.AllSwitches)
                {
                    SendPacket(peer, new CommonGenericSwitchStatePacket
                    {
                        NetId = genericSwitch.NetId,
                        IsOn = genericSwitch.IsOn
                    }, DeliveryMethod.ReliableOrdered);
                }

                break;

            case PlayerLoadingState.ReadyForTrainSets:
                // Inform client of total trainsets to be loaded
                SendPacket(peer, new ClientboundLoadStateInfoPacket
                {
                    LoadingState = PlayerLoadingState.ReadyForTrainSets,
                    ItemsToLoad = (uint)Trainset.allSets.Count()
                }, DeliveryMethod.ReliableOrdered);

                // Send trains
                foreach (Trainset set in Trainset.allSets)
                {
                    try
                    {
                        SendSpawnTrainset(set.cars, false, false, peer);
                    }
                    catch (Exception e)
                    {
                        LogWarning($"Exception when trying to send train set spawn data for [{set?.firstCar?.ID}, {set?.firstCar?.GetNetId()}]\r\n{e.Message}\r\n{e.StackTrace}");
                    }
                }

                break;

            case PlayerLoadingState.ReadyForItems:
                // Send Inventory and world items
                SendShopStock(peer);

                // Co-op: hand the joining player the shared inventory
                SharedInventoryManager.Instance.Server_SeedFromHostInventory();
                if (TryGetServerPlayer(peer, out var itemsPlayer))
                    SharedInventoryManager.Instance.Server_SendFullInventory(itemsPlayer);

                break;

            case PlayerLoadingState.ReadyForJobs:

                // Send Job Data
                foreach (StationController station in StationController.allStations)
                {
                    if (NetworkedStationController.GetFromStationController(station, out NetworkedStationController netStation))
                    {
                        //only send active jobs (available or in progress) - new clients don't need to know about old jobs
                        NetworkedJob[] jobs = netStation.NetworkedJobs
                            .Where(j => j.Job.State == JobState.Available || j.Job.State == JobState.InProgress)
                            .ToArray();

                        for (int i = 0; i < jobs.Length; i++)
                        {
                            SendJobsCreatePacket(netStation, [jobs[i]], peer);
                        }
                    }
                    else
                    {
                        LogError($"Sending job packets... Failed to get NetworkedStation from station {station?.stationInfo?.Name}");
                    }
                }
                break;

            case PlayerLoadingState.ReadyForTiles:
                // Send Hazmat data
                break;

            case PlayerLoadingState.Complete:

                break;

            default:
                LogWarning($"Player {player.Username} sent unexpected load state: {packet.LoadState}");
                KickPlayer(player);

                break;
        }

        player.LoadingState = packet.LoadState;

        if (packet.LoadState == PlayerLoadingState.Complete)
        {
            Log($"Player {player.Username} has completed loading");

            // Send the new player to all other players
            ClientboundPlayerJoinedPacket clientboundPlayerJoinedPacket = new()
            {
                PlayerId = player.PlayerId,
                Username = player.Username,
                IsVR = player.IsVR,
                CharacterId = player.CharacterId,
                CharacterSHA256 = player.CharacterSHA256,
                CrewName = player.CrewName,
                TrackingData = player.TrackingData,
                Posture = player.Posture,
                IsOnCar = player.CarId != 0,
                CarID = player.CarId,
            };

            SendPacketToAll(clientboundPlayerJoinedPacket, DeliveryMethod.ReliableOrdered, PlayerLoadingState.Complete, peer);

            // Announce player joined
            ChatManager.ServerMessage(player.Username + " joined the game", null, player);

            // Send existing players
            foreach (ServerPlayer otherPlayer in ServerPlayers)
            {
                if (player.PlayerId == otherPlayer.PlayerId)
                    continue;

                SendPacket(peer, new ClientboundPlayerJoinedPacket
                {
                    PlayerId = otherPlayer.PlayerId,
                    Username = otherPlayer.Username,
                    CharacterId = otherPlayer.CharacterId,
                    CharacterSHA256 = otherPlayer.CharacterSHA256,
                    IsVR = otherPlayer.IsVR,
                    CrewName = otherPlayer.CrewName,
                    CarID = otherPlayer.CarId,
                    TrackingData = otherPlayer.TrackingData,  // full merged state
                    Posture = otherPlayer.Posture,
                    IsOnCar = otherPlayer.CarId != 0,
                }, DeliveryMethod.ReliableOrdered);
            }

            SendPacket(peer, new ClientboundRemoveLoadingScreenPacket(), DeliveryMethod.ReliableOrdered);
            PlayerReady?.Invoke(player);
        }
    }

    private void OnServerboundPlayerPositionPacket(ServerboundPlayerPositionPacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
        {
            LogWarning($"Received Player Position from {peer.GetType()}, peerId: {peer.Id}, but could not find matching player.");
            return;
        }

        // If the player's car has changed, remove the player from the old car
        if (packet.CarID == 0 && player.CarId != 0)
        {
            if (NetworkedTrainCar.TryGet(player.CarId, out NetworkedTrainCar currentCar) && currentCar != null)
                currentCar.Server_RemovePlayer(player);
        }

        // If the player is on a car, update the car's player list
        if (packet.CarID != 0 && NetworkedTrainCar.TryGet(packet.CarID, out NetworkedTrainCar newCar) && newCar != null)
            newCar.Server_PlayerOnCar(player);

        // Merge incoming delta into stored state
        player.TrackingData = player.TrackingData.MergeFrom(packet.TrackingData);
        player.CarId = packet.CarID;
        player.Posture = packet.Posture;

        SendPacketToAll(new ClientboundPlayerPositionPacket
        {
            PlayerId = player.PlayerId,
            TrackingData = packet.TrackingData,
            Posture = packet.Posture,
            IsOnCar = packet.IsOnCar,
            CarID = packet.CarID
        }, DeliveryMethod.Sequenced, PlayerLoadingState.Complete, peer);
    }

    private void OnServerboundPlayerPreferenceUpdatePacket(ServerboundPlayerPreferenceUpdatePacket packet, ITransportPeer peer)
    {
        Dictionary<PlayerPreference, string> preferences = [];

        if (!TryGetServerPlayer(peer, out ServerPlayer player))
        {
            LogWarning($"Received Player Preferences Update from {peer.GetType()}, peerId: {peer.Id}, but could not find matching player.");
            return;
        }

        if (preferences.Count > 0)
            SendPlayerPreferencesUpdate(player, preferences);
    }

    private void OnCommonModelChangePacket(CommonModelChangePacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
        {
            LogWarning($"Received Model Change from {peer.GetType()}, peerId: {peer.Id}, but could not find matching player.");
            return;
        }

        packet.PlayerId = player.PlayerId;
        player.CharacterId = packet.CharacterId;
        player.CharacterSHA256 = packet.SHA256Hash;

        if (!Multiplayer.PlayerModelRegistry.TryGetModelById(out _, packet.CharacterId, packet.SHA256Hash) && !string.IsNullOrEmpty(packet.SHA256Hash))
            SendCharacterRequest(peer, packet.CharacterId, packet.SHA256Hash);

        SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.Complete, peer);
    }

    private void OnCommonModelRequestPacket(CommonModelRequestPacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
        {
            LogWarning($"Received Model Request from {peer.GetType()}, peerId: {peer.Id}, but could not find matching player.");
            return;
        }

        Multiplayer.PlayerModelRegistry.RequestModelTransfer
        (
            peer,
            packet.CharacterId,
            packet.SHA256Hash,
            (peer, characterId, sha256Hash, length) =>
            {
                SendPacket
                (
                    peer,
                    new CommonModelMetadataPacket
                    {
                        CharacterId = characterId,
                        SHA256Hash = sha256Hash,
                        BundleSize = length
                    },
                    DeliveryMethod.ReliableOrdered
                );
            }
        );
    }

    private void OnCommonModelMetadataPacket(CommonModelMetadataPacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
        {
            LogWarning($"Received Model Metadata from {peer.GetType()}, peerId: {peer.Id}, but could not find matching player.");
            return;
        }
        var result = Multiplayer.PlayerModelRegistry.RequestModel
        (
            peer,
            packet.CharacterId,
            packet.SHA256Hash,
            packet.BundleSize
        );

        if (result)
        {
            SendPacket
            (
                peer,
                new CommonModelBeginTransferPacket
                {
                    CharacterId = packet.CharacterId,
                    SHA256Hash = packet.SHA256Hash,
                },
                DeliveryMethod.ReliableOrdered
            );
        }
    }

    private void OnCommonModelBeginTransferPacket(CommonModelBeginTransferPacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
        {
            LogWarning($"Received Model Begin Transfer from {peer.GetType()}, peerId: {peer.Id}, but could not find matching player.");
            return;
        }

        Multiplayer.PlayerModelRegistry.SendPlayerModel
        (
            peer,
            (peer, chunkPacket) => SendPacket(peer, chunkPacket, DeliveryMethod.ReliableOrdered, NetworkChannel.FileTransfer),
            packet.CharacterId,
            packet.SHA256Hash
        );
    }

    private void OnCommonModelChunkPacket(CommonModelChunkPacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
        {
            LogWarning($"Received Model Chunk from {peer.GetType()}, peerId: {peer.Id}, but could not find matching player.");
            return;
        }
        Multiplayer.PlayerModelRegistry.ProcessChunk
        (
            packet.SHA256Hash,
            packet.ChunkIndex,
            packet.ChunkData,
            peer
        );
    }

    private void OnServerboundTimeAdvancePacket(ServerboundTimeAdvancePacket packet, ITransportPeer peer)
    {

        if (!fastTravelAdvancesTime)
        {
            TryGetServerPlayer(peer, out ServerPlayer player);
            LogWarning($"Player {player?.Username} sent a TimeAdvance request, but FastTravelAdvancesTime is disabled");
            return;
        }

        SendPacketToAll
        (
            new ClientboundTimeAdvancePacket
            {
                amountOfTimeToSkipInSeconds = packet.amountOfTimeToSkipInSeconds
            },
            DeliveryMethod.ReliableUnordered,
            PlayerLoadingState.ReadyForWorldState,
            peer
        );
    }

    private void OnCommonChangeJunctionPacket(CommonChangeJunctionPacket packet, ITransportPeer peer)
    {
        SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForWorldState, peer);
    }

    private void OnCommonRotateTurntablePacket(CommonRotateTurntablePacket packet, ITransportPeer peer)
    {
        SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForWorldState, peer);
    }

    private void OnCommonCouplerInteractionPacket(CommonCouplerInteractionPacket packet, ITransportPeer peer)
    {
        if (!peerToPlayer.TryGetValue(peer, out var player))
        {
            LogWarning($"Received Coupler Interaction from {peer.GetType()}, peerId: {peer.Id}, but could not find matching player.");
            return;
        }

        //todo: add validation that to ensure the client is near the coupler - this packet may also be used for remote operations and may need to factor that in in the future
        if (NetworkedTrainCar.TryGet(packet.NetId, out NetworkedTrainCar netTrainCar))
        {
            if (netTrainCar.Server_ValidateCouplerInteraction(packet, player))
            {
                //passed validation, send to all but the originator
                SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, peer);
            }
            else
            {
                LogDebug(() => $"OnCommonCouplerInteractionPacket([{packet.Flags}, {netTrainCar.CurrentID}, {packet.NetId}], {player.PlayerId}) Sending validation failure");
                //failed validation notify client
                SendPacket
                (
                    peer,
                    new CommonCouplerInteractionPacket
                    {
                        NetId = packet.NetId,
                        Flags = (ushort)CouplerInteractionType.NoAction,
                        IsFrontCoupler = packet.IsFrontCoupler,
                    },
                    DeliveryMethod.ReliableOrdered
                );
            }
        }
        else
        {
            LogDebug(() => $"OnCommonCouplerInteractionPacket([{packet.Flags}, {netTrainCar.CurrentID}, {packet.NetId}], {player.PlayerId}) Sending destroy");
            //Car doesn't exist, tell client to delete it
            SendDestroyTrainCar(netTrainCar, peer);
        }
    }

    //private void OnCommonTrainCouplePacket(CommonTrainCouplePacket packet, ITransportPeer peer)
    //{
    //    SendPacketToAll(packet, DeliveryMethod.ReliableUnordered, peer);
    //}

    private void OnCommonTrainUncouplePacket(CommonTrainUncouplePacket packet, ITransportPeer peer)
    {
        SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, peer);
    }

    private void OnCommonHoseConnectedPacket(CommonHoseConnectedPacket packet, ITransportPeer peer)
    {
        SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, peer);
    }

    private void OnCommonHoseDisconnectedPacket(CommonHoseDisconnectedPacket packet, ITransportPeer peer)
    {
        SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, peer);
    }

    private void OnCommonMuConnectedPacket(CommonMuConnectedPacket packet, ITransportPeer peer)
    {
        SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, peer);
    }

    private void OnCommonMuDisconnectedPacket(CommonMuDisconnectedPacket packet, ITransportPeer peer)
    {
        SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, peer);
    }

    private void OnCommonCockFiddlePacket(CommonCockFiddlePacket packet, ITransportPeer peer)
    {
        SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, peer);
    }

    private void OnCommonBrakeCylinderReleasePacket(CommonBrakeCylinderReleasePacket packet, ITransportPeer peer)
    {
        SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, peer);
    }

    private void OnCommonHandbrakePositionPacket(CommonHandbrakePositionPacket packet, ITransportPeer peer)
    {
        SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, peer);
    }

    private void OnCommonPaintThemePacket(CommonPaintThemePacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
            return;

        if (!NetworkedTrainCar.TryGet(packet.NetId, out NetworkedTrainCar netTrainCar))
            return;

        if (!PaintThemeLookup.Instance.TryGet(packet.PaintThemeId, out PaintTheme paint) || paint == null)
        {
            LogWarning($"Received paint theme change for {netTrainCar?.CurrentID}, but paint theme id '{packet.PaintThemeId}' does not exist.");
            return;
        }

        Log($"Received paint theme change for {netTrainCar?.CurrentID}, theme '{paint.AssetName}'");

        LogDebug(() => $"OnCommonPaintThemePacket() [{netTrainCar?.CurrentID}, {packet.NetId}], area: {packet.TargetArea}, paint: [{paint?.AssetName}, {packet.PaintThemeId}]");

        netTrainCar?.Server_ValidatePaintThemeChange(packet.TargetArea, paint, player);

        //SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, peer);
    }

    private void OnServerboundAddCoalPacket(ServerboundAddCoalPacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
            return;

        if (!NetworkedTrainCar.TryGet(packet.NetId, out NetworkedTrainCar networkedTrainCar))
            return;

        //is value valid?
        if (float.IsNaN(packet.CoalMassDelta))
            return;

        if (!NetworkLifecycle.Instance.IsHost(player))
        {
            //is player close enough to add coal?
            if ((player.WorldPosition - networkedTrainCar.transform.position).sqrMagnitude <= networkedTrainCar.CarLengthSq)
                networkedTrainCar.firebox?.fireboxCoalControlPort.ExternalValueUpdate(packet.CoalMassDelta);
        }
    }

    private void OnServerboundTenderCoalPacket(ServerboundTenderCoalPacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
            return;

        if (!NetworkedTrainCar.TryGet(packet.NetId, out NetworkedTrainCar networkedTrainCar))
            return;

        // is value valid?
        if (float.IsNaN(packet.CoalMassDelta))
            return;

        if (!NetworkLifecycle.Instance.IsHost(player))
        {
            //is player close enough to add/remove coal?
            if ((player.WorldPosition - networkedTrainCar.transform.position).sqrMagnitude <= networkedTrainCar.CarLengthSq)
                networkedTrainCar.coalPile?.coalConsumePort.ExternalValueUpdate(packet.CoalMassDelta);
        }
    }

    private void OnServerboundFireboxIgnitePacket(ServerboundFireboxIgnitePacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
            return;

        if (!NetworkedTrainCar.TryGet(packet.NetId, out NetworkedTrainCar networkedTrainCar))
            return;

        if (!NetworkLifecycle.Instance.IsHost(player))
        {
            //is player close enough to ignite firebox?
            if ((player.WorldPosition - networkedTrainCar.transform.position).sqrMagnitude <= networkedTrainCar.CarLengthSq)
                networkedTrainCar.firebox?.Ignite();
        }
    }

    private void OnCommonTrainPortsPacket(CommonTrainPortsPacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
            return;
        if (!NetworkedTrainCar.TryGet(packet.NetId, out NetworkedTrainCar networkedTrainCar))
            return;

        //if not the host && validation fails then ignore packet
        if (!NetworkLifecycle.Instance.IsHost(player))
        {
            bool flag = networkedTrainCar.Server_ValidateClientSimFlowPacket(player, packet);

            //LogDebug(() => $"OnCommonTrainPortsPacket from {player.Username}, Not host, valid: {flag}");
            if (!flag)
            {
                return;
            }
        }

        SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, peer);
    }

    private void OnServerboundTrainControlAuthorityPacket(ServerboundTrainControlAuthorityPacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
            return;
        if (!NetworkedTrainCar.TryGet(packet.NetId, out NetworkedTrainCar networkedTrainCar))
            return;

        networkedTrainCar.Server_ReceiveAuthorityRequest(packet.PortNetId, player, packet.RequestAuthority);
    }

    private void OnCommonTrainFusesPacket(CommonTrainFusesPacket packet, ITransportPeer peer)
    {
        SendPacketToAll(packet, DeliveryMethod.ReliableOrdered, PlayerLoadingState.ReadyForTrainSets, peer);
    }

    private void OnServerboundTrainSyncRequestPacket(ServerboundTrainSyncRequestPacket packet)
    {
        if (NetworkedTrainCar.TryGet(packet.NetId, out NetworkedTrainCar networkedTrainCar))
            networkedTrainCar.Server_DirtyAllState();
    }

    private void OnServerboundTrainDeleteRequestPacket(ServerboundTrainDeleteRequestPacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
            return;
        if (!NetworkedTrainCar.TryGet(packet.NetId, out NetworkedTrainCar networkedTrainCar))
            return;

        if (networkedTrainCar.HasPlayers())
        {
            LogWarning($"{player.Username} tried to delete a train with players in it!");
            return;
        }

        TrainCar trainCar = networkedTrainCar.TrainCar;
        float cost = trainCar.playerSpawnedCar ? 0.0f : Mathf.RoundToInt(Globals.G.GameParams.DeleteCarMaxPrice);
        if (!Inventory.Instance.RemoveMoney(cost))
        {
            LogWarning($"{player.Username} tried to delete a train without enough money to do so!");
            return;
        }

        Job job = JobsManager.Instance.GetJobOfCar(trainCar.logicCar);
        switch (job?.State)
        {
            case JobState.Available:
                job.ExpireJob();
                break;
            case JobState.InProgress:
                JobsManager.Instance.AbandonJob(job);
                break;
        }

        var garageRef = trainCar.GetComponent<HomeGarageReference>();
        if (garageRef != null && garageRef.garageCarSpawner != null)
        {
            // Clear the countdown so players can request the car immediately
            trainCar.visitChecker?.recentlyVisitedTimer?.StopCountdown();
            garageRef.garageCarSpawner.ReturnCarHome(trainCar);
        }
        else
        {
            CarSpawner.Instance.DeleteCar(trainCar);
            UnusedTrainCarDeleter.Instance.ClearInvalidCarReferencesAfterManualDelete();
        }
    }

    private void OnServerboundTrainRerailRequestPacket(ServerboundTrainRerailRequestPacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
            return;
        if (!NetworkedTrainCar.TryGet(packet.NetId, out NetworkedTrainCar networkedTrainCar))
            return;
        if (!NetworkedRailTrack.TryGet(packet.TrackId, out NetworkedRailTrack networkedRailTrack))
            return;

        TrainCar trainCar = networkedTrainCar.TrainCar;
        Vector3 position = packet.Position + WorldMover.currentMove;

        //Check if player is a Newbie (currently shared with all players)
        float cost = TutorialHelper.InRestrictedMode || rerailController != null && rerailController.isPlayerNewbie ? 0f :
            RerailController.CalculatePrice((networkedTrainCar.transform.position - position).magnitude, trainCar.carType, Globals.G.GameParams.RerailMaxPrice);

        if (!Inventory.Instance.RemoveMoney(cost))
        {
            LogWarning($"{player.Username} tried to rerail a train without enough money to do so!");
            return;
        }

        trainCar.Rerail(networkedRailTrack.RailTrack, position, packet.Forward);
    }

    private void OnServerboundTrainSpawnRequestPacket(ServerboundTrainSpawnRequestPacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
            return;

        if (!NetworkedRailTrack.TryGet(packet.TrackNetId, out NetworkedRailTrack networkedRailTrack) || networkedRailTrack == null)
        {
            LogWarning($"{player.Username} tried to spawn a car on invalid track netId: {packet.TrackNetId}");
            return;
        }

        if (!Components.TrainComponentLookup.Instance.LiveryFromId(packet.LiveryId, out TrainCarLivery livery) || livery == null || livery.prefab == null)
        {
            LogWarning($"{player.Username} tried to spawn a car with invalid livery Id: {packet.LiveryId}");
            return;
        }

        // Check spawn location on track is valid
        var kinked = networkedRailTrack.RailTrack.GetKinkedPointSet().points;
        if (packet.Index < 0 || packet.Index >= kinked.Length)
        {
            LogWarning($"{player.Username} tried to spawn a car at an invalid index: {packet.Index}");
            return;
        }

        var spawnPoint = kinked[packet.Index];
        var startPoint = (Vector3)kinked.First().position;// + WorldMover.currentMove;
        var endpoint = (Vector3)kinked.Last().position;// + WorldMover.currentMove;

        // Check there's enough space for the car
        var carBounds = CarSpawner.GetBoundsOfCar(livery.prefab);
        if (!CarSpawner.IsThereSpaceForCarOnPoint(spawnPoint, startPoint, endpoint, carBounds.extents))
        {
            LogWarning($"{player.Username} tried to spawn a car, but there's no room on the track");
            return;
        }

        // Check player is within range of the spawn point
        float playerDistanceToSpawn = (player.AbsoluteWorldPosition - (Vector3)spawnPoint.position).magnitude;
        if (playerDistanceToSpawn > CommsRadioCarSpawner.SIGNAL_RANGE && !Mathf.Approximately(playerDistanceToSpawn, CommsRadioCarSpawner.SIGNAL_RANGE))
        {
            LogWarning($"{player.Username} tried to spawn a train {playerDistanceToSpawn:F2}m away (max: {CommsRadioCarSpawner.SIGNAL_RANGE}m)");
            return;
        }

        Vector3 forward = packet.WithTrackDirection ? spawnPoint.forward : -spawnPoint.forward;

        TrainCar spawnedCar = CarSpawner.Instance.SpawnCarFromRemote(livery.prefab, networkedRailTrack.RailTrack, (Vector3)spawnPoint.position, forward);
    }

    private void OnServerboundWorkTrainRequestPacket(ServerboundWorkTrainRequestPacket packet, ITransportPeer peer)
    {
        TrainCar trainCar;
        NetworkedTrainCar networkedTrainCar;

        var rpcResponse = new SpawnResponse() { Response = SpawnResponse.ResponseType.InUse };

        if (!TryGetServerPlayer(peer, out ServerPlayer player))
            return;

        LogDebug(() => $"OnServerboundWorkTrainRequestPacket() from : {player.Username}, trackNetId: {packet.TrackNetId}, liveryId: {packet.LiveryId}, index: {packet.Index}, withTrackDirection: {packet.WithTrackDirection}");

        if (!NetworkedRailTrack.TryGet(packet.TrackNetId, out NetworkedRailTrack networkedRailTrack) || networkedRailTrack == null)
        {
            LogWarning($"{player.Username} tried to request a work train on invalid track netId: {packet.TrackNetId}");
            return;
        }

        if (!Components.TrainComponentLookup.Instance.LiveryFromId(packet.LiveryId, out TrainCarLivery livery) || livery == null || livery.prefab == null)
        {
            LogWarning($"{player.Username} tried to request a work train with invalid livery Id: {packet.LiveryId}");
            return;
        }

        // Check spawn location on track is valid
        var kinked = networkedRailTrack.RailTrack.GetKinkedPointSet().points;
        if (packet.Index < 0 || packet.Index >= kinked.Length)
        {
            LogWarning($"{player.Username} tried to spawn a car at an invalid index: {packet.Index}");
            return;
        }

        var spawnPoint = kinked[packet.Index];
        var startPoint = (Vector3)kinked.First().position;
        var endpoint = (Vector3)kinked.Last().position;

        // Check there's enough space for the car
        var carBounds = CarSpawner.GetBoundsOfCar(livery.prefab);
        if (!CarSpawner.IsThereSpaceForCarOnPoint(spawnPoint, startPoint, endpoint, carBounds.extents))
        {
            LogWarning($"{player.Username} tried to spawn a car, but there's no room on the track");
            return;
        }

        // Check player is within range of the spawn point
        float playerDistanceToSpawn = (player.AbsoluteWorldPosition - (Vector3)spawnPoint.position).magnitude;
        if (playerDistanceToSpawn > CommsRadioCarSpawner.SIGNAL_RANGE && !Mathf.Approximately(playerDistanceToSpawn, CommsRadioCarSpawner.SIGNAL_RANGE))
        {
            LogWarning($"{player.Username} tried to spawn a train {playerDistanceToSpawn:F2}m away (max: {CommsRadioCarSpawner.SIGNAL_RANGE}m)");
            return;
        }

        Vector3 forward = packet.WithTrackDirection ? spawnPoint.forward : -spawnPoint.forward;

        // Check if this is a garage loco
        bool isGarageCar = GarageCarSpawner.Spawners.TryGetValue(livery, out var selectedGarageSpawner);

        trainCar = isGarageCar ? selectedGarageSpawner.GetCar(livery) : CarSpawner.Instance.AllCars.FirstOrDefault(tc => tc.carLivery == livery);

        // Check if the car exists and is not in use - applies to both garage and non-garage cars
        if (trainCar != null)
        {
            if (NetworkedTrainCar.TryGetFromTrainCar(trainCar, out networkedTrainCar) && networkedTrainCar != null)
            {
                if (networkedTrainCar.InUse(out LocoInUseData.LocoInUseReason reason, out float timeout))
                {
                    LogDebug(() => $"OnServerboundWorkTrainRequestPacket() {player.Username} tried to request a work train of {livery.id} but NetworkedTrainCar is in use, reason: {reason}, timeout: {timeout}");
                    rpcResponse.Reason = reason;
                    rpcResponse.Timeout = timeout;
                    SendRpcResponse(packet.TicketId, rpcResponse, peer);
                    return;
                }
            }
            else
            {
                LogWarning($"{player.Username} tried to request a work train of {livery.id} but NetworkedTrainCar not found");
                return;
            }
        }

        if (isGarageCar)
        {
            var price = Mathf.Min(selectedGarageSpawner.garageType.summonPrice, Globals.G.GameParams.WorkTrainSummonMaxPrice);
            if (!Inventory.Instance.RemoveMoney(price))
            {
                LogWarning($"{player.Username} tried to request a work train without enough money to do so!");
                rpcResponse.Response = SpawnResponse.ResponseType.InsufficientFunds;
                SendRpcResponse(packet.TicketId, rpcResponse, peer);

                return;
            }
        }

        if (trainCar == null)
        {
            LogDebug(() => $"OnServerboundWorkTrainRequestPacket() {player.Username} tried to request a work train of {livery.id} but no existing car found, spawning new car");
            trainCar = CarSpawner.Instance.SpawnCrewVehicle(livery, networkedRailTrack.RailTrack, (Vector3)spawnPoint.position, forward, selectedGarageSpawner);

            SendSpawnTrainset([trainCar], true, true);
        }
        else
        {
            // Checks passed, call the work train
            trainCar = CarSpawner.Instance.SpawnCrewVehicle(livery, networkedRailTrack.RailTrack, (Vector3)spawnPoint.position, forward, selectedGarageSpawner);
        }

        rpcResponse.Response = SpawnResponse.ResponseType.Success;
        SendRpcResponse(packet.TicketId, rpcResponse, peer);
    }

    private void OnServerboundLicensePurchaseRequestPacket(ServerboundLicensePurchaseRequestPacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
            return;

        JobLicenseType_v2 jobLicense = null;
        GeneralLicenseType_v2 generalLicense = null;
        float? price = packet.IsJobLicense
            ? (jobLicense = Globals.G.Types.jobLicenses.Find(l => l.id == packet.Id))?.price
            : (generalLicense = Globals.G.Types.generalLicenses.Find(l => l.id == packet.Id))?.price;

        if (!price.HasValue)
        {
            LogWarning($"{player.Username} tried to purchase an invalid {(packet.IsJobLicense ? "job" : "general")} license with id {packet.Id}!");
            return;
        }

        CareerManagerDebtController.Instance.RefreshExistingDebtsState();
        if (CareerManagerDebtController.Instance.NumberOfNonZeroPricedDebts > 0)
        {
            LogWarning($"{player.Username} tried to purchase a {(packet.IsJobLicense ? "job" : "general")} license with id {packet.Id} while having existing debts!");
            return;
        }

        if (!Inventory.Instance.RemoveMoney(price.Value))
        {
            LogWarning($"{player.Username} tried to purchase a {(packet.IsJobLicense ? "job" : "general")} license with id {packet.Id} without enough money to do so!");
            return;
        }

        if (packet.IsJobLicense)
            LicenseManager.Instance.AcquireJobLicense(jobLicense);
        else
            LicenseManager.Instance.AcquireGeneralLicense(generalLicense);
    }
    private void OnServerboundJobValidateRequestPacket(ServerboundJobValidateRequestPacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out ServerPlayer player))
            return;

        if (!NetworkedJob.Get(packet.JobNetId, out NetworkedJob networkedJob))
        {
            LogWarning($"Received job validation request from {player.DisplayName}, but job with netId {packet.JobNetId} was not found.");

            SendPacket(peer, new ClientboundJobValidateResponsePacket { JobNetId = packet.JobNetId, Invalid = true }, DeliveryMethod.ReliableOrdered);
            return;
        }

        // Find the station and validator
        if (!NetworkedStationController.Get(packet.StationNetId, out NetworkedStationController networkedStationController) || networkedStationController.JobValidator == null)
        {
            LogWarning($"Received job validation request from {player.DisplayName} for job {networkedJob?.Job?.ID} at station with netId {packet.StationNetId}, StationController found: {networkedStationController != null}, JobValidator found: {networkedStationController?.JobValidator != null}");
            return;
        }

        LogDebug(() => $"OnServerboundJobValidateRequestPacket() Validating {packet.JobNetId}, Validation Type: {packet.validationType} overview: {networkedJob.JobOverview != null}, booklet: {networkedJob.JobBooklet != null}");
        switch (packet.validationType)
        {
            case ValidationType.JobOverview:
                if (networkedJob.JobOverview == null)
                {
                    LogWarning($"Received job validation request from {player.DisplayName} for job {networkedJob?.Job?.ID} but JobOverview is null.");
                    return;
                }
                var jobOverview = networkedJob.JobOverview.GetTrackedItem<JobOverview>();
                if (jobOverview != null)
                {
                    JobRejectReason rejectReason = GetJobRejectReason(jobOverview.job, player.Guid);
                    if (rejectReason != JobRejectReason.None)
                    {
                        Log($"Refused job {networkedJob.Job?.ID} for {player.DisplayName}: {rejectReason}");
                        SendPacket(peer, new ClientboundJobValidateResponsePacket { JobNetId = packet.JobNetId, RejectReason = rejectReason }, DeliveryMethod.ReliableOrdered);
                        return;
                    }

                    JobValidator_Patch.ProcessJobOverviewFor(networkedStationController.JobValidator, jobOverview, player.Guid);
                    return;
                }
                break;

            case ValidationType.JobBooklet:
                if (networkedJob.JobBooklet == null)
                {
                    LogWarning($"Received job validation request from {player.DisplayName} for job {networkedJob?.Job?.ID} but JobBooklet is null.");
                    return;
                }
                var jobBooklet = networkedJob.JobBooklet.GetTrackedItem<JobBooklet>();
                if (jobBooklet != null)
                {
                    networkedStationController.JobValidator.ValidateJob(jobBooklet);
                    return;
                }
                break;
        }

        //SendPacket(peer, new ClientboundJobValidateResponsePacket { JobNetId = packet.JobNetId, Invalid = false }, DeliveryMethod.ReliableUnordered);
    }

    // Same checks and order as JobValidator.ProcessJobOverview, so the client can print the matching report itself
    private static JobRejectReason GetJobRejectReason(Job job, Guid owner)
    {
        if (job.State != JobState.Available)
            return JobRejectReason.None;

        if (!DV.Common.GameFeatureFlags.IsAllowed(DV.Common.GameFeatureFlags.Flag.UseJobValidator))
            return JobRejectReason.TutorialRestricted;

        if (NetworkedJob.CountActiveJobsOwnedBy(owner) >= LicenseManager.Instance.GetNumberOfAllowedConcurrentJobs())
            return JobRejectReason.ConcurrentJobsLimit;

        if (!LicenseManager.Instance.IsLicensedForJob(JobLicenseType_v2.ToV2List(job.requiredLicenses)))
            return JobRejectReason.MissingLicense;

        if (!CareerManagerDebtController.Instance.IsPlayerAllowedToTakeJob())
            return JobRejectReason.Debt;

        return JobRejectReason.None;
    }

    private void OnServerboundJobsRequestPacket(ServerboundJobsRequestPacket packet, ITransportPeer peer)
    {
        LogDebug(() => $"ServerboundJobsRequestPacket for station {packet.StationNetId}");

        if (!NetworkedStationController.Get(packet.StationNetId, out var networkedStationController))
        {
            LogWarning($"ServerboundJobsRequestPacket() invalid station net id {packet.StationNetId}");
            return;
        }

        CoroutineManager.Instance.Run(SendJobsToClientsOnRequest(packet, networkedStationController));
    }

    private IEnumerator SendJobsToClientsOnRequest(ServerboundJobsRequestPacket packet, NetworkedStationController networkedStationController)
    {
        if (PersistentJobs.Active)
        {
            if (PersistentJobs.ResumeCoroRunning)
                LogDebug(() => $"ServerboundJobsRequestPacket station {packet.StationNetId} is probably resuming cars, waiting");

            while (PersistentJobs.ResumeCoroRunning)
                yield return null;
        }

        if (packet.GenerateJobs)
        {
            LogDebug(() => $"ServerboundJobsRequestPacket requested job generation for station {packet.StationNetId}");

            if (!networkedStationController.StationController.ProceduralJobsController.IsJobGenerationActive)
            {
                networkedStationController.StationController.ProceduralJobsController.TryToGenerateJobs();
                yield return null;
            }
            else
            {
                LogDebug(() => $"ServerboundJobsRequestPacket station {packet.StationNetId} is already generating, won´t trigger again");
            }
        }

        if (PersistentJobs.Active)
        {
            if (PersistentJobs.ResumeCoroRunning)
                LogDebug(() => $"ServerboundJobsRequestPacket station {packet.StationNetId} is probably resuming cars, waiting");

            while (PersistentJobs.ResumeCoroRunning)
                yield return null;
        }

        if (networkedStationController.StationController.ProceduralJobsController.IsJobGenerationActive)
            LogDebug(() => $"Station {networkedStationController.StationController.stationInfo.YardID} is still generating jobs, will wait with sending");

        while (networkedStationController.StationController.ProceduralJobsController.IsJobGenerationActive)
            yield return null;

        NetworkedJob[] send = (packet.SpecificJobsNetIds.Any())
            ? networkedStationController.NetworkedJobs.Where(nj => packet.SpecificJobsNetIds.Contains(nj.NetId)).ToArray()
            : networkedStationController.NetworkedJobs.Where(nj => !packet.ExcludeJobNetId.Contains(nj.NetId)).ToArray();

        NetworkLifecycle.Instance.Server.SendJobsCreatePacket(networkedStationController, send);
    }

    private void OnServerboundWarehouseMachineControllerRequestPacket(ServerboundWarehouseMachineControllerRequestPacket packet, ITransportPeer peer)
    {
        LogDebug(() => $"ServerboundWarehouseMachineControllerRequestPacket(): {packet.NetId}");

        if (!TryGetServerPlayer(peer, out ServerPlayer player))
        {
            LogWarning($"ServerboundWarehouseMachineControllerRequestPacket() ServerPlayer not found: {peer.Id}");
            return;
        }

        //Todo: add check for player authorisation to use loading/uloading machines

        //Find the warehouse
        if (!NetworkedWarehouseMachineController.Get(packet.NetId, out var targetWarehouse))
        {
            LogWarning($"ServerboundWarehouseMachineControllerRequestPacket() WarehouseMachineController not found. NetId: {packet.NetId}");
            return;
        }

        //Todo: add check for player distance from machine

        targetWarehouse.ServerProcessWarehouseAction(packet.WarehouseAction);
    }

    private void OnCommonChatPacket(CommonChatPacket packet, ITransportPeer peer)
    {
        if (TryGetServerPlayer(peer, out ServerPlayer player))
            ChatManager.ProcessMessage(packet.message, player);
    }
    #endregion

    #region Unconnected Packet Handling
    private void OnUnconnectedPingPacket(UnconnectedPingPacket packet, IPEndPoint endPoint)
    {
        //Log($"OnUnconnectedPingPacket({endPoint.Address})");
        //SendUnconnectedPacket(packet, endPoint.Address.ToString(), endPoint.Port);
    }

    private void OnCommonPitStopInteractionPacket(CommonPitStopInteractionPacket packet, ITransportPeer peer)
    {
        bool foundPlayer = TryGetServerPlayer(peer, out var player);
        if (!foundPlayer)
        {
            LogWarning($"Received Pit Stop Plug Interaction, but player was not found");
        }
        else
        {
            if (NetworkedPitStopStation.Get(packet.NetId, out NetworkedPitStopStation controller))
                controller.ProcessInteractionPacketAsHost(packet, player);
            else
                LogWarning($"OnCommonPitStopInteractionPacket() Failed to find PitStopStation with netId: {packet.NetId}");
        }
    }

    private void OnCommonPitStopPlugInteractionPacket(CommonPitStopPlugInteractionPacket packet, ITransportPeer peer)
    {
        bool foundPlayer = TryGetServerPlayer(peer, out var player);
        if (!foundPlayer)
        {
            LogWarning($"Received Pit Stop Plug Interaction, but player was not found");
            SendNetSerializablePacket(peer, new CommonPitStopPlugInteractionPacket
            {
                NetId = packet.NetId,
                InteractionType = (byte)PitStopStationInteractionType.Reject
            }, DeliveryMethod.ReliableOrdered);
        }

        if (NetworkedPluggableObject.Get(packet.NetId, out NetworkedPluggableObject plug) && foundPlayer)
        {
            plug.ProcessInteractionPacketAsHost(packet, player);
        }
        else
        {
            LogError($"OnCommonPitStopInteractionPacket() Failed to find PitStopStation with netId: {packet.NetId}");
        }
    }

    private void OnCommonItemChangePacket(CommonItemChangePacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out var player))
            return;

        LogDebug(() => $"OnCommonItemChangePacket({packet?.Items?.Count}, {peer.Id} (\"{player.Username}\"))");

        //LogDebug(() =>
        //{
        //    string debug = "";

        //    foreach (var item in packet?.Items)
        //    {
        //        debug += "UpdateType: " + item?.UpdateType + "\r\n";
        //        debug += "itemNetId: " + item?.ItemNetId + "\r\n";
        //        debug += "PrefabName: " + item?.PrefabName + "\r\n";
        //        debug += "Equipped: " + item?.ItemState + "\r\n";
        //        debug += "Position: " + item?.ItemPosition + "\r\n";
        //        debug += "Rotation: " + item?.ItemRotation + "\r\n";
        //        debug += "ThrowDirection: " + item?.ThrowDirection + "\r\n";
        //        debug += "Player: " + item?.Player + "\r\n";
        //        debug += "CarNetId: " + item?.CarNetId + "\r\n";
        //        debug += "AttachedFront: " + item?.AttachedFront + "\r\n";

        //        debug += "States:";

        //        if (item.States != null)
        //            foreach (var state in item?.States)
        //                debug += "\r\n\t" + state.Key + ": " + state.Value;
        //    }

        //    return debug;
        //}

        //);

        NetworkedItemManager.Instance.ReceiveSnapshots(packet.Items, player);
    }

    private void OnServerboundPlayerInventoryPacket(ServerboundPlayerInventoryPacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out var player))
            return;

        player.SavedInventory = packet.Items;

        // Co-op: the most recent report becomes the shared inventory that every player
        // receives on join. (Per-player inventories are still recorded on ServerPlayer
        // for the future non-co-op mode.)
        Components.SaveGame.NetworkedSaveGameManager.Instance.Server_SetSharedInventory(packet.Items);

        LogDebug(() => $"Received inventory report from {player.Username} with {packet.Items?.Length ?? 0} items");
    }

    private void OnServerboundInventoryStorePacket(ServerboundInventoryStorePacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out var player))
            return;

        SharedInventoryManager.Instance.Server_StoreWorldItem(packet.ItemNetId, player);
    }

    private void OnServerboundInventoryRemovePacket(ServerboundInventoryRemovePacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out var player))
            return;

        SharedInventoryManager.Instance.Server_RemoveFromInventory(packet.EntryId, packet.Dropped, packet.Position, packet.Rotation, player, packet.State);
    }

    private void OnServerboundMoneyStashPacket(ServerboundMoneyStashPacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out var player))
            return;

        if (!NetworkedItem.TryGet(packet.ItemNetId, out NetworkedItem netItem) || netItem.Item == null)
        {
            LogWarning($"Money stash requested by {player.Username} for netId {packet.ItemNetId}, but the item does not exist");
            return;
        }

        if (!netItem.TryGetComponent(out IMoney money) || !money.ShouldDestroyOnUse)
        {
            LogWarning($"Money stash requested by {player.Username} for netId {packet.ItemNetId}, but it is not a money item");
            return;
        }

        if (!netItem.transform.PlayerCanReach(player, 1))
        {
            LogWarning($"Money stash requested by {player.Username} for netId {packet.ItemNetId}, but they are too far away");
            return;
        }

        double amount = money.TrySpend(money.Amount);
        Inventory.Instance.AddMoney(amount);

        Log($"{player.Username} stashed ${amount} (item {packet.ItemNetId}); crediting shared wallet");

        // Destroying the item propagates to all clients through the normal item destroy path
        UnityEngine.Object.Destroy(netItem.gameObject);
    }

    private void OnCommonCashRegisterWithModulesActionPacket(CommonCashRegisterWithModulesActionPacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out var player))
        {
            LogWarning($"Cash Register With Modules Action received, but player was not found");
            return;
        }

        if (!NetworkedCashRegisterWithModules.Get(packet.NetId, out NetworkedCashRegisterWithModules netCashRegister))
        {
            LogWarning($"Cash Register With Modules Action received for netId: {packet.NetId}, but cash register does not exist!");
            return;
        }

        Log($"Cash Register With Modules Action received for {netCashRegister.GetObjectPath()}, Action: {packet.Action}, Amount: {packet.Amount}");
        netCashRegister.Server_ProcessCashRegisterAction(player, packet);
    }

    private void OnCommonGenericSwitchStatePacket(CommonGenericSwitchStatePacket packet, ITransportPeer peer)
    {
        if (!TryGetServerPlayer(peer, out var player))
        {
            LogWarning($"Received Generic Switch State, but player was not found");
            return;
        }

        if (!NetworkedGenericSwitch.TryGet(packet.NetId, out NetworkedGenericSwitch netSwitch))
        {
            LogWarning($"Received Generic Switch State from \"{player.Username}\" for switch {packet.NetId}, but switch does not exist!");
            return;
        }

        netSwitch.Server_ReceiveSwitchState(packet.IsOn, player);
    }

    #endregion
}
