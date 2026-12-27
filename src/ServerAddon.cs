using System;
using System.Collections.Generic;
using Hkmp.Api.Server;
using Hkmp.Api.Server.Networking;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Packet.Data;

namespace HpSync {
    /// <summary>
    /// HKMP server addon. It does not simulate gameplay and has no Unity dependency.
    ///
    /// Responsibilities:
    ///  - assign exactly one HP-sync host per gameplay scene (lowest player ID in that scene);
    ///  - tell every client in the scene who the host is (and whether it is the host itself);
    ///  - accept DamageRequest packets from non-host clients and forward them only to the host;
    ///  - accept HpSnapshot packets only from the current host and relay them to the other
    ///    clients in that scene.
    ///
    /// Because the server never draws or simulates anything, this class works both when the
    /// host is started from the in-game HKMP menu (ModServerManager) and in HKMPServer.exe.
    /// </summary>
    public class HpSyncServerAddon : ServerAddon {
        private IServerAddonNetworkSender<S2CPacketId> _sender;
        private IServerManager _manager;

        // Last scene we saw each player enter. HKMP clears CurrentScene before firing the
        // player-leave event, so this map is needed to know which scene lost a member.
        private readonly Dictionary<ushort, string> _lastScenes = new Dictionary<ushort, string>();

        private sealed class ActiveEncounter {
            public string SceneName;
            public string BossKey;
            public byte RewardKind;
            public uint Version;
            public bool Active;
            public readonly HashSet<ushort> Participants = new HashSet<ushort>();
        }

        // At most one active boss encounter per scene. The server owns this state so it
        // survives host changes and so players who died and left the arena remain on the
        // participant list until the host reports the final victory.
        private readonly Dictionary<string, ActiveEncounter> _encounters =
            new Dictionary<string, ActiveEncounter>(StringComparer.Ordinal);
        private uint _encounterVersion;

        // Everyone who has been in a room since it was last empty.
        private readonly Dictionary<string, HashSet<ushort>> _visitors =
            new Dictionary<string, HashSet<ushort>>(StringComparer.Ordinal);

        public HpSyncServerAddon() {
        }

        protected override string Name {
            get { return AddonInfo.Name; }
        }

        protected override string Version {
            get { return AddonInfo.Version; }
        }

        public override bool NeedsNetwork {
            get { return true; }
        }

        public override void Initialize(IServerApi serverApi) {
            _manager = serverApi.ServerManager;
            _sender = serverApi.NetServer.GetNetworkSender<S2CPacketId>(this);

            IServerAddonNetworkReceiver<C2SPacketId> receiver =
                serverApi.NetServer.GetNetworkReceiver<C2SPacketId>(
                    this,
                    new Func<C2SPacketId, IPacketData>(InstantiateC2S)
                );

            receiver.RegisterPacketHandler<DamageRequestData>(
                C2SPacketId.DamageRequest,
                OnDamageRequest
            );
            receiver.RegisterPacketHandler<HpSnapshotData>(
                C2SPacketId.HpSnapshot,
                OnHpSnapshot
            );
            receiver.RegisterPacketHandler<SceneRegisterData>(
                C2SPacketId.SceneRegister,
                OnSceneRegister
            );
            receiver.RegisterPacketHandler<BossFrameData>(
                C2SPacketId.BossFrame,
                OnBossFrame
            );
            receiver.RegisterPacketHandler<BossEventData>(
                C2SPacketId.BossEvent,
                OnBossEvent
            );
            receiver.RegisterPacketHandler<EncounterStartRequestData>(
                C2SPacketId.EncounterStartRequest,
                OnEncounterStartRequest
            );
            receiver.RegisterPacketHandler<EncounterStateData>(
                C2SPacketId.EncounterStateUpdate,
                OnEncounterStateUpdate
            );
            receiver.RegisterPacketHandler<EncounterStateData>(
                C2SPacketId.EncounterRewardReport,
                OnEncounterStateUpdate
            );
            receiver.RegisterPacketHandler<ElevatorFrameData>(
                C2SPacketId.ElevatorFrame,
                OnElevatorFrame
            );

            receiver.RegisterPacketHandler<BossCreditData>(C2SPacketId.BossCredit, OnBossCredit);
            receiver.RegisterPacketHandler<ElevatorCallData>(C2SPacketId.ElevatorCall, OnElevatorCall);
            receiver.RegisterPacketHandler<CoopSignalData>(C2SPacketId.CoopSignal, OnCoopSignal);

            _manager.PlayerEnterSceneEvent += OnPlayerEnterScene;
            _manager.PlayerLeaveSceneEvent += OnPlayerLeaveScene;
            _manager.PlayerDisconnectEvent += OnPlayerDisconnect;

            Logger.Info("[HpSync] Server relay addon initialized (HKMP v2.4.3)");
        }

        private static IPacketData InstantiateC2S(C2SPacketId id) {
            switch (id) {
                case C2SPacketId.DamageRequest:
                    return new PacketDataCollection<DamageRequestData>();
                case C2SPacketId.HpSnapshot:
                    return new HpSnapshotData();
                case C2SPacketId.SceneRegister:
                    return new SceneRegisterData();
                case C2SPacketId.BossFrame:
                    return new BossFrameData();
                case C2SPacketId.BossEvent:
                    return new PacketDataCollection<BossEventData>();
                case C2SPacketId.EncounterStartRequest:
                    return new EncounterStartRequestData();
                case C2SPacketId.EncounterStateUpdate:
                case C2SPacketId.EncounterRewardReport:
                    return new EncounterStateData();
                case C2SPacketId.ElevatorFrame:
                    return new ElevatorFrameData();
                case C2SPacketId.BossCredit:
                    return new PacketDataCollection<BossCreditData>();
                case C2SPacketId.ElevatorCall:
                    return new PacketDataCollection<ElevatorCallData>();
                case C2SPacketId.CoopSignal:
                    return new PacketDataCollection<CoopSignalData>();
                default:
                    throw new ArgumentOutOfRangeException("id");
            }
        }

        #region Scene membership and host assignment

        private void OnSceneRegister(ushort senderId, SceneRegisterData data) {
            try {
                if (data == null || _manager == null || _sender == null) {
                    return;
                }
                IServerPlayer sender = _manager.GetPlayer(senderId);
                if (sender == null) {
                    return;
                }
                string scene = sender.CurrentScene;
                if (string.IsNullOrEmpty(scene) ||
                    !string.Equals(scene, data.SceneName, StringComparison.Ordinal)) {
                    // Client is in a menu / loading screen or its scene info is stale.
                    return;
                }
                _lastScenes[senderId] = scene;
                AddVisitor(scene, senderId, false);

                // Re-broadcast so an existing host notices a newly registering player and
                // sends its snapshot immediately.
                BroadcastSceneState(scene);
                // A player who connects while a boss encounter is already running missed
                // the original Active broadcast. Send all active locks so the arena stays
                // closed for them even if they are currently in another scene.
                SendActiveEncountersToPlayer(senderId);
            } catch (Exception e) {
                Logger.Error("[HpSync] Error while registering client scene: " + e);
            }
        }

        private void OnPlayerEnterScene(IServerPlayer player) {
            try {
                if (player == null) {
                    return;
                }
                string scene = player.CurrentScene;
                if (string.IsNullOrEmpty(scene)) {
                    _lastScenes.Remove(player.Id);
                    return;
                }
                _lastScenes[player.Id] = scene;
                AddVisitor(scene, player.Id, true);

                ActiveEncounter encounter;
                if (_encounters.TryGetValue(scene, out encounter) && encounter != null &&
                    encounter.Active) {
                    // Normally the lock prevents this, but a fast client can enter in the
                    // same moment the fight starts. Such a player is part of the fight now.
                    encounter.Participants.Add(player.Id);
                }

                BroadcastSceneState(scene);
                // Includes the encounter of this scene (if any) as well as locks of other
                // scenes that were started before this player connected or changed scene.
                SendActiveEncountersToPlayer(player.Id);
            } catch (Exception e) {
                Logger.Error("[HpSync] Error while handling player entering scene: " + e);
            }
        }

        private void OnPlayerLeaveScene(IServerPlayer player) {
            try {
                if (player == null) {
                    return;
                }
                string scene;
                if (!_lastScenes.TryGetValue(player.Id, out scene)) {
                    scene = player.CurrentScene;
                }
                _lastScenes.Remove(player.Id);
                BroadcastSceneState(scene);
                HandleEncounterAfterMemberLeft(scene, player.Id);
            } catch (Exception e) {
                Logger.Error("[HpSync] Error while handling player leaving scene: " + e);
            }
        }

        private void OnPlayerDisconnect(IServerPlayer player) {
            try {
                if (player == null) {
                    return;
                }
                string scene;
                if (!_lastScenes.TryGetValue(player.Id, out scene)) {
                    scene = player.CurrentScene;
                }
                _lastScenes.Remove(player.Id);
                foreach (HashSet<ushort> visitors in _visitors.Values) {
                    visitors.Remove(player.Id); // IDs can be reused
                }
                foreach (ActiveEncounter encounter in _encounters.Values) {
                    if (encounter != null && encounter.Participants.Remove(player.Id)) {
                        BroadcastEncounterState(encounter, false, 0);
                    }
                }
                BroadcastSceneState(scene);
                HandleEncounterAfterMemberLeft(scene, player.Id);
            } catch (Exception e) {
                Logger.Error("[HpSync] Error while handling player disconnect: " + e);
            }
        }

        /// <summary>
        /// Computes the lowest player ID currently in the given scene. Returns false when
        /// the scene is empty.
        /// </summary>
        private bool TryComputeSceneHost(string scene, out ushort hostId, out int memberCount) {
            hostId = 0;
            memberCount = 0;
            if (_manager == null || string.IsNullOrEmpty(scene)) {
                return false;
            }
            IReadOnlyCollection<IServerPlayer> players = _manager.Players;
            if (players == null) {
                return false;
            }
            bool found = false;
            foreach (IServerPlayer player in players) {
                if (player == null ||
                    !string.Equals(player.CurrentScene, scene, StringComparison.Ordinal)) {
                    continue;
                }
                memberCount++;
                if (!found || player.Id < hostId) {
                    hostId = player.Id;
                    found = true;
                }
            }
            return found;
        }

        private void BroadcastSceneState(string scene) {
            if (_manager == null || _sender == null || string.IsNullOrEmpty(scene)) {
                return;
            }
            ushort hostId;
            int memberCount;
            if (!TryComputeSceneHost(scene, out hostId, out memberCount)) {
                return;
            }
            IReadOnlyCollection<IServerPlayer> players = _manager.Players;
            if (players == null) {
                return;
            }
            foreach (IServerPlayer player in players) {
                try {
                    if (player == null ||
                        !string.Equals(player.CurrentScene, scene, StringComparison.Ordinal)) {
                        continue;
                    }
                    SceneStateData state = new SceneStateData();
                    state.SceneName = scene;
                    state.HostId = hostId;
                    state.MemberCount = memberCount;
                    state.IsHost = player.Id == hostId;
                    _sender.SendSingleData(S2CPacketId.SceneState, state, player.Id);
                } catch (Exception e) {
                    // A client may be disconnecting or may not have negotiated the addon yet.
                    // It will register its scene again and receive a fresh state.
                    Logger.Warn("[HpSync] Could not send scene state to player " +
                                (player == null ? "?" : player.Id.ToString()) + ": " + e.Message);
                }
            }
        }

        #endregion

        #region Shared credit and lift calls

        private void AddVisitor(string scene, ushort playerId, bool entering) {
            HashSet<ushort> visitors;
            if (!_visitors.TryGetValue(scene, out visitors)) {
                visitors = new HashSet<ushort>();
                _visitors[scene] = visitors;
            }
            ushort hostId;
            int memberCount;
            if (entering && TryComputeSceneHost(scene, out hostId, out memberCount) &&
                memberCount == 1) {
                visitors.Clear(); // a new visit to an empty room
            }
            visitors.Add(playerId);
        }

        private void OnBossCredit(ushort senderId, BossCreditData data) {
            try {
                HashSet<ushort> visitors;
                if (data == null || !_visitors.TryGetValue(data.SceneName, out visitors) ||
                    !visitors.Contains(senderId)) {
                    return;
                }
                foreach (ushort id in visitors) {
                    if (id != senderId && _manager.GetPlayer(id) != null) {
                        _sender.SendCollectionData<BossCreditData>(S2CPacketId.BossCredit, data, id);
                    }
                }
            } catch (Exception e) {
                Logger.Error("[HpSync] Error while sharing boss credit: " + e);
            }
        }

        private void OnCoopSignal(ushort senderId, CoopSignalData data) {
            try {
                IServerPlayer sender = _manager.GetPlayer(senderId);
                if (data == null || sender == null || sender.CurrentScene != data.SceneName) {
                    return;
                }
                foreach (KeyValuePair<ushort, string> pair in _lastScenes) {
                    if (pair.Key != senderId && pair.Value == data.SceneName) {
                        _sender.SendCollectionData<CoopSignalData>(
                            S2CPacketId.CoopSignal, data, pair.Key);
                    }
                }
            } catch (Exception e) {
                Logger.Error("[HpSync] Error while forwarding a co-op signal: " + e);
            }
        }

        private void OnElevatorCall(ushort senderId, ElevatorCallData data) {
            try {
                IServerPlayer sender = _manager.GetPlayer(senderId);
                ushort hostId;
                int memberCount;
                if (data == null || sender == null || sender.CurrentScene != data.SceneName ||
                    !TryComputeSceneHost(data.SceneName, out hostId, out memberCount) ||
                    hostId == senderId) {
                    return;
                }
                _sender.SendCollectionData<ElevatorCallData>(S2CPacketId.ElevatorCall, data, hostId);
            } catch (Exception e) {
                Logger.Error("[HpSync] Error while forwarding lift call: " + e);
            }
        }

        #endregion

        #region Boss encounter state (start, lock, kill credit)

        private uint NextEncounterVersion() {
            _encounterVersion++;
            if (_encounterVersion == 0) {
                _encounterVersion = 1;
            }
            return _encounterVersion;
        }

        private void AddSceneMembersToEncounter(ActiveEncounter encounter) {
            if (encounter == null || _manager == null) {
                return;
            }
            IReadOnlyCollection<IServerPlayer> players = _manager.Players;
            if (players == null) {
                return;
            }
            foreach (IServerPlayer player in players) {
                if (player != null &&
                    string.Equals(player.CurrentScene, encounter.SceneName, StringComparison.Ordinal)) {
                    encounter.Participants.Add(player.Id);
                }
            }
        }

        private EncounterStateData BuildEncounterState(
            ActiveEncounter encounter,
            bool cleared,
            byte rewardKind
        ) {
            EncounterStateData state = new EncounterStateData();
            state.SceneName = encounter.SceneName;
            state.BossKey = encounter.BossKey;
            state.Version = encounter.Version;
            state.Active = encounter.Active;
            state.Cleared = cleared;
            state.RewardKind = rewardKind;
            state.ParticipantCount = (ushort)Math.Min(encounter.Participants.Count, ushort.MaxValue);
            ushort hostId;
            int memberCount;
            if (TryComputeSceneHost(encounter.SceneName, out hostId, out memberCount)) {
                state.SenderId = hostId;
            }
            return state;
        }

        private void BroadcastEncounterState(ActiveEncounter encounter, bool cleared, byte rewardKind) {
            if (encounter == null || _manager == null || _sender == null) {
                return;
            }
            IReadOnlyCollection<IServerPlayer> players = _manager.Players;
            if (players == null) {
                return;
            }
            foreach (IServerPlayer recipient in players) {
                try {
                    if (recipient == null) {
                        continue;
                    }
                    EncounterStateData state = BuildEncounterState(encounter, cleared, rewardKind);
                    _sender.SendSingleData(S2CPacketId.EncounterState, state, recipient.Id);
                } catch (Exception e) {
                    Logger.Warn("[HpSync] Could not send encounter state to player " +
                                (recipient == null ? "?" : recipient.Id.ToString()) + ": " + e.Message);
                }
            }
        }

        private void SendEncounterStateToPlayer(ActiveEncounter encounter, ushort playerId) {
            if (encounter == null || _manager == null || _sender == null) {
                return;
            }
            try {
                _sender.SendSingleData(
                    S2CPacketId.EncounterState,
                    BuildEncounterState(encounter, false, 0),
                    playerId
                );
            } catch (Exception e) {
                Logger.Warn("[HpSync] Could not send encounter state to player " + playerId + ": " + e.Message);
            }
        }

        /// <summary>
        /// Sends the authoritative state of every active encounter to one player. Used for
        /// late joiners and for players changing scenes so an already started encounter
        /// cannot be entered just because its original Active broadcast was missed.
        /// </summary>
        private void SendActiveEncountersToPlayer(ushort playerId) {
            if (_manager == null || _sender == null) {
                return;
            }
            foreach (ActiveEncounter encounter in _encounters.Values) {
                if (encounter != null && encounter.Active) {
                    SendEncounterStateToPlayer(encounter, playerId);
                }
            }
        }

        private void SendEncounterRewards(ActiveEncounter encounter) {
            if (encounter == null || encounter.RewardKind == 0 || _manager == null || _sender == null) {
                return;
            }
            foreach (ushort participantId in encounter.Participants) {
                IServerPlayer participant = _manager.GetPlayer(participantId);
                if (participant == null) {
                    continue;
                }
                try {
                    EncounterRewardData reward = new EncounterRewardData();
                    reward.SceneName = encounter.SceneName;
                    reward.BossKey = encounter.BossKey;
                    reward.Version = encounter.Version;
                    reward.RewardKind = encounter.RewardKind;
                    _sender.SendSingleData(S2CPacketId.EncounterReward, reward, participantId);
                } catch (Exception e) {
                    Logger.Warn("[HpSync] Could not send encounter reward to player " +
                                participantId + ": " + e.Message);
                }
            }
        }

        /// <summary>
        /// A non-host started an encounter locally. Forward the request to the current host
        /// of that scene; only the host decides when the encounter really starts and reports
        /// the authoritative Active=true state back to the server.
        /// </summary>
        private void OnEncounterStartRequest(ushort senderId, EncounterStartRequestData data) {
            try {
                if (data == null || _manager == null || _sender == null) {
                    return;
                }
                IServerPlayer sender = _manager.GetPlayer(senderId);
                if (sender == null) {
                    return;
                }
                string scene = sender.CurrentScene;
                if (string.IsNullOrEmpty(scene) ||
                    !string.Equals(scene, data.SceneName, StringComparison.Ordinal)) {
                    return;
                }
                ActiveEncounter existing;
                if (_encounters.TryGetValue(scene, out existing) && existing != null && existing.Active) {
                    return;
                }
                ushort hostId;
                int memberCount;
                if (!TryComputeSceneHost(scene, out hostId, out memberCount) || memberCount < 2) {
                    return;
                }
                if (hostId == senderId) {
                    return;
                }
                data.SenderId = senderId;
                _sender.SendSingleData(S2CPacketId.EncounterStartRequest, data, hostId);
            } catch (Exception e) {
                Logger.Error("[HpSync] Error while forwarding encounter start request: " + e);
            }
        }

        /// <summary>
        /// Host -> server. Active=true registers/locks the encounter and snapshots every
        /// player currently inside the arena as a participant. Active=false with Cleared=true
        /// is the final boss defeat: rewards are sent to ALL recorded participants, including
        /// players who died and respawned outside, then the scene lock is released.
        /// </summary>
        private void OnEncounterStateUpdate(ushort senderId, EncounterStateData data) {
            try {
                if (data == null || _manager == null || _sender == null) {
                    return;
                }
                IServerPlayer sender = _manager.GetPlayer(senderId);
                if (sender == null) {
                    return;
                }
                string scene = sender.CurrentScene;
                if (string.IsNullOrEmpty(scene) ||
                    !string.Equals(scene, data.SceneName, StringComparison.Ordinal)) {
                    return;
                }
                ushort hostId;
                int memberCount;
                if (!TryComputeSceneHost(scene, out hostId, out memberCount) || memberCount < 1) {
                    return;
                }
                if (senderId != hostId) {
                    return;
                }

                ActiveEncounter encounter;
                _encounters.TryGetValue(scene, out encounter);

                if (data.Active) {
                    bool isNew = encounter == null || !encounter.Active;
                    if (isNew) {
                        encounter = new ActiveEncounter();
                        encounter.SceneName = scene;
                        encounter.Active = true;
                        encounter.Version = NextEncounterVersion();
                        _encounters[scene] = encounter;
                    }
                    if (!string.IsNullOrEmpty(data.BossKey)) {
                        encounter.BossKey = data.BossKey;
                    }
                    if (data.RewardKind != 0) {
                        encounter.RewardKind = data.RewardKind;
                    }
                    AddSceneMembersToEncounter(encounter);
                    BroadcastEncounterState(encounter, false, 0);
                    Logger.Info("[HpSync] Encounter active: scene=" + scene +
                                ", boss=" + encounter.BossKey +
                                ", participants=" + encounter.Participants.Count);
                } else {
                    if (encounter == null || !encounter.Active) {
                        return;
                    }
                    bool cleared = data.Cleared && encounter.RewardKind != 0;
                    if (cleared) {
                        encounter.Version = NextEncounterVersion();
                        SendEncounterRewards(encounter);
                    }
                    encounter.Active = false;
                    if (!cleared) {
                        encounter.Version = NextEncounterVersion();
                    }
                    BroadcastEncounterState(encounter, cleared, cleared ? encounter.RewardKind : (byte)0);
                    _encounters.Remove(scene);
                    Logger.Info("[HpSync] Encounter ended: scene=" + scene +
                                ", boss=" + encounter.BossKey +
                                ", cleared=" + cleared +
                                ", participants=" + encounter.Participants.Count);
                }
            } catch (Exception e) {
                Logger.Error("[HpSync] Error while updating encounter state: " + e);
            }
        }

        /// <summary>
        /// Keeps an active encounter alive across host changes, and releases its lock when
        /// everybody has left the arena (for example after a party wipe/respawn).
        /// </summary>
        private void HandleEncounterAfterMemberLeft(string scene, ushort leavingPlayerId) {
            if (string.IsNullOrEmpty(scene) || _manager == null || _sender == null) {
                return;
            }
            ActiveEncounter encounter;
            if (!_encounters.TryGetValue(scene, out encounter) || encounter == null || !encounter.Active) {
                return;
            }
            ushort hostId;
            int memberCount;
            if (!TryComputeSceneHost(scene, out hostId, out memberCount)) {
                encounter.Active = false;
                encounter.Version = NextEncounterVersion();
                BroadcastEncounterState(encounter, false, 0);
                _encounters.Remove(scene);
                Logger.Info("[HpSync] Encounter cancelled (scene empty): scene=" + scene +
                            ", boss=" + encounter.BossKey);
                return;
            }
            // A new host may have been assigned. Give it the current state so it can resume
            // the fight or, if it still has the local arena loaded, re-assert authority.
            SendEncounterStateToPlayer(encounter, hostId);
        }

        #endregion

        #region Packet relaying

        private void OnBossFrame(ushort senderId, BossFrameData data) {
            RelayBossFromHost(senderId, S2CPacketId.BossFrame, data);
        }

        private void OnBossEvent(ushort senderId, BossEventData data) {
            RelayBossFromHost(senderId, S2CPacketId.BossEvent, data);
        }

        private void OnElevatorFrame(ushort senderId, ElevatorFrameData data) {
            RelayElevatorFromHost(senderId, data);
        }

        /// <summary>
        /// Elevator positions are accepted only from the server-assigned scene host, only
        /// while at least two players share the scene, and are forwarded only to the other
        /// players currently in that same scene.
        /// </summary>
        private void RelayElevatorFromHost(ushort senderId, ElevatorFrameData data) {
            try {
                if (data == null || _manager == null || _sender == null) {
                    return;
                }
                IServerPlayer sender = _manager.GetPlayer(senderId);
                if (sender == null) {
                    return;
                }
                string senderScene = sender.CurrentScene;
                if (string.IsNullOrEmpty(senderScene) || string.IsNullOrEmpty(data.SceneName) ||
                    !string.Equals(data.SceneName, senderScene, StringComparison.Ordinal)) {
                    return;
                }
                ushort hostId;
                int memberCount;
                if (!TryComputeSceneHost(senderScene, out hostId, out memberCount) || memberCount < 2) {
                    return;
                }
                if (senderId != hostId) {
                    return;
                }
                if (data.Elevators == null || data.Elevators.Count == 0) {
                    return;
                }
                data.SenderId = senderId;
                IReadOnlyCollection<IServerPlayer> players = _manager.Players;
                if (players == null) {
                    return;
                }
                foreach (IServerPlayer recipient in players) {
                    try {
                        if (recipient == null || recipient.Id == senderId ||
                            !string.Equals(recipient.CurrentScene, senderScene, StringComparison.Ordinal)) {
                            continue;
                        }
                        _sender.SendSingleData(S2CPacketId.ElevatorFrame, data, recipient.Id);
                    } catch (Exception e) {
                        Logger.Warn("[HpSync] Could not relay elevator frame to player " +
                                    (recipient == null ? "?" : recipient.Id.ToString()) + ": " + e.Message);
                    }
                }
            } catch (Exception e) {
                Logger.Error("[HpSync] Error while relaying elevator frame: " + e);
            }
        }

        /// <summary>
        /// Boss data is only accepted from the server-assigned scene host and only
        /// forwarded to the other players currently in that same scene. The server never
        /// interprets FSM or variable contents.
        /// </summary>
        private void RelayBossFromHost(ushort senderId, S2CPacketId packetId, IPacketData data) {
            try {
                if (data == null || _manager == null || _sender == null) {
                    return;
                }
                string scene = null;
                if (data is BossFrameData) {
                    scene = ((BossFrameData)data).SceneName;
                } else if (data is BossEventData) {
                    scene = ((BossEventData)data).SceneName;
                }
                if (scene == null) {
                    return;
                }
                IServerPlayer sender = _manager.GetPlayer(senderId);
                if (sender == null) {
                    return;
                }
                string senderScene = sender.CurrentScene;
                if (string.IsNullOrEmpty(senderScene) ||
                    !string.Equals(scene, senderScene, StringComparison.Ordinal)) {
                    return;
                }

                ushort hostId;
                int memberCount;
                if (!TryComputeSceneHost(senderScene, out hostId, out memberCount) || memberCount < 2) {
                    return;
                }
                if (senderId != hostId) {
                    return;
                }

                if (data is BossFrameData) {
                    ((BossFrameData)data).SenderId = senderId;
                } else {
                    ((BossEventData)data).SenderId = senderId;
                }

                IReadOnlyCollection<IServerPlayer> players = _manager.Players;
                if (players == null) {
                    return;
                }
                foreach (IServerPlayer recipient in players) {
                    try {
                        if (recipient == null || recipient.Id == senderId ||
                            !string.Equals(recipient.CurrentScene, senderScene, StringComparison.Ordinal)) {
                            continue;
                        }
                        if (data is BossEventData) {
                            // Collection: several events in one net tick must all survive.
                            _sender.SendCollectionData<BossEventData>(
                                packetId, (BossEventData)data, recipient.Id);
                        } else {
                            _sender.SendSingleData(packetId, data, recipient.Id);
                        }
                    } catch (Exception e) {
                        Logger.Warn("[HpSync] Could not relay boss packet to player " +
                                    (recipient == null ? "?" : recipient.Id.ToString()) + ": " + e.Message);
                    }
                }
            } catch (Exception e) {
                Logger.Error("[HpSync] Error while relaying boss packet: " + e);
            }
        }

        /// <summary>
        /// Forwards a non-host player's hit request to the current host of its scene.
        /// </summary>
        private void OnDamageRequest(ushort senderId, DamageRequestData data) {
            try {
                if (data == null || _manager == null || _sender == null) {
                    return;
                }
                IServerPlayer sender = _manager.GetPlayer(senderId);
                if (sender == null) {
                    return;
                }
                string scene = sender.CurrentScene;
                if (string.IsNullOrEmpty(scene) ||
                    !string.Equals(data.SceneName, scene, StringComparison.Ordinal)) {
                    // Stale request from a scene transition or unsolicited data: drop it.
                    return;
                }

                ushort hostId;
                int memberCount;
                if (!TryComputeSceneHost(scene, out hostId, out memberCount) || memberCount < 2) {
                    return;
                }
                if (hostId == senderId) {
                    // The host applies its own hits locally and must not request them from itself.
                    return;
                }

                // Never trust a client-supplied sender id.
                data.SenderId = senderId;
                _sender.SendCollectionData<DamageRequestData>(
                    S2CPacketId.DamageRequest,
                    data,
                    hostId
                );
            } catch (Exception e) {
                Logger.Error("[HpSync] Error while forwarding damage request: " + e);
            }
        }

        /// <summary>
        /// Relays an authoritative HP snapshot from the current scene host to every other
        /// player in that scene.
        /// </summary>
        private void OnHpSnapshot(ushort senderId, HpSnapshotData data) {
            try {
                if (data == null || _manager == null || _sender == null) {
                    return;
                }
                IServerPlayer sender = _manager.GetPlayer(senderId);
                if (sender == null) {
                    return;
                }
                string scene = sender.CurrentScene;
                if (string.IsNullOrEmpty(scene) ||
                    !string.Equals(data.SceneName, scene, StringComparison.Ordinal)) {
                    return;
                }

                ushort hostId;
                int memberCount;
                if (!TryComputeSceneHost(scene, out hostId, out memberCount) || memberCount < 2) {
                    return;
                }
                if (senderId != hostId) {
                    // Only the currently assigned scene host may publish HP snapshots.
                    return;
                }

                data.SenderId = senderId;

                IReadOnlyCollection<IServerPlayer> players = _manager.Players;
                if (players == null) {
                    return;
                }
                foreach (IServerPlayer recipient in players) {
                    try {
                        if (recipient == null || recipient.Id == senderId ||
                            !string.Equals(recipient.CurrentScene, scene, StringComparison.Ordinal)) {
                            continue;
                        }
                        // Single data: a newer snapshot overwrites any older pending one.
                        _sender.SendSingleData(S2CPacketId.HpSnapshot, data, recipient.Id);
                    } catch (Exception e) {
                        Logger.Warn("[HpSync] Could not relay HP snapshot to player " +
                                    (recipient == null ? "?" : recipient.Id.ToString()) + ": " + e.Message);
                    }
                }
            } catch (Exception e) {
                Logger.Error("[HpSync] Error while relaying HP snapshot: " + e);
            }
        }

        #endregion
    }
}
