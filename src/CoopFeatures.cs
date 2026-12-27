using System;
using System.Collections.Generic;
using Hkmp.Api.Client;
using Hkmp.Networking.Packet.Data;
using HutongGames.PlayMaker;
using UnityEngine;

namespace HpSync {
    /// <summary>
    /// Optional co-op features added in 1.7.0: boss toughness by player count, boss target
    /// switching, shared boss credit and calling a host-driven lift from a client.
    /// </summary>
    public partial class ClientSyncEngine {
        // PlayerData bools that record a boss victory. Only these can be shared.
        private static readonly string[] BossCreditFields = new string[] {
            "falseKnightDefeated", "falseKnightDreamDefeated", "mawlekDefeated",
            "giantFlyDefeated", "giantBuzzerDefeated", "blocker1Defeated", "blocker2Defeated",
            "hornet1Defeated", "hornetOutskirtsDefeated", "collectorDefeated",
            "mageLordDefeated", "mageLordDreamDefeated", "infectedKnightDreamDefeated",
            "defeatedDungDefender", "defeatedMegaBeamMiner", "defeatedMegaBeamMiner2",
            "flukeMotherDefeated", "megaMossChargerDefeated", "defeatedNightmareGrimm",
            "killedInfectedKnight", "killedMimicSpider", "killedMegaJellyfish",
            "killedTraitorLord", "killedHiveKnight", "killedBlackKnight", "killedGrimm",
            "killedHollowKnight"
        };
        private const float CreditPollInterval = 0.5f;
        private const float LiftCallInterval = 1f;
        private const float LiftCallMaxDistance = 6f;

        private readonly Dictionary<ulong, float> _damageCarry = new Dictionary<ulong, float>();
        private readonly HashSet<FsmGameObject> _retargeted = new HashSet<FsmGameObject>();
        private float _lastTargetSwitch = -999f;
        private int _targetIndex;
        private HashSet<string> _creditKnown;
        private float _lastCreditPoll = -999f;
        private float _lastLiftCall = -999f;

        private void InitializeCoopFeatures() {
            _receiver.RegisterPacketHandler<BossCreditData>(S2CPacketId.BossCredit, OnBossCredit);
            _receiver.RegisterPacketHandler<ElevatorCallData>(S2CPacketId.ElevatorCall, OnElevatorCall);
            _receiver.RegisterPacketHandler<CoopSignalData>(S2CPacketId.CoopSignal, OnCoopSignal);
            // Another save means another set of flags: take a new baseline, share nothing.
            Modding.ModHooks.SavegameLoadHook += OnCreditSaveLoaded;
            Modding.ModHooks.NewGameHook += ForgetBossCredit;
        }

        private void OnCreditSaveLoaded(int slot) {
            ForgetBossCredit();
        }

        private void ForgetBossCredit() {
            _creditKnown = null;
        }

        private void ClearCoopSceneState() {
            _damageCarry.Clear();
            ClearSignalState();
            RestoreBossTargets();
            _lastTargetSwitch = -999f;
        }

        #region Boss toughness

        /// <summary>
        /// Instead of editing boss HP (FSMs overwrite it and read it for phases), the host
        /// divides damage dealt to bosses; fractions are carried over between hits.
        /// </summary>
        private int ScaleBossDamage(HealthManager hm, int damage) {
            ulong id;
            EntityRef refs;
            if (damage <= 0 || _config.BossHpPerExtraPlayer <= 0f || !_hostKnown || !_isHost ||
                _sceneMemberCount <= 1 || hm == null || !_hmIds.TryGetValue(hm, out id) ||
                !_entities.TryGetValue(id, out refs) || refs == null || !refs.IsBossLike) {
                return damage;
            }
            float carry;
            _damageCarry.TryGetValue(id, out carry);
            float exact = damage / (1f + _config.BossHpPerExtraPlayer * (_sceneMemberCount - 1)) + carry;
            int whole = (int)exact;
            if (whole < 1) {
                _damageCarry[id] = 0f;
                return 1;
            }
            _damageCarry[id] = exact - whole;
            return whole;
        }

        private HitInstance ScaleBossHit(HealthManager hm, HitInstance hit) {
            try {
                if (hit.DamageDealt <= 0 || hit.Multiplier <= 0f) {
                    return hit;
                }
                int full = (int)Math.Round(hit.DamageDealt * hit.Multiplier);
                int scaled = ScaleBossDamage(hm, full);
                if (scaled != full) {
                    hit.DamageDealt = scaled;
                    hit.Multiplier = 1f;
                }
            } catch (Exception e) {
                LogErrorThrottled("scaling boss damage", e);
            }
            return hit;
        }

        #endregion

        #region Boss target switching

        private void HostTargetTick(float now) {
            if (_config.BossTargetSwitchSeconds <= 0f ||
                now - _lastTargetSwitch < _config.BossTargetSwitchSeconds ||
                HeroController.instance == null) {
                return;
            }
            _lastTargetSwitch = now;
            GameObject hero = HeroController.instance.gameObject;
            List<GameObject> players = new List<GameObject>();
            players.Add(hero);
            foreach (IClientPlayer player in _api.ClientManager.Players) {
                if (player != null && player.IsInLocalScene && player.PlayerContainer != null) {
                    players.Add(player.PlayerContainer);
                }
            }
            _targetIndex = (_targetIndex + 1) % players.Count;
            GameObject target = players[_targetIndex];

            foreach (BossActor actor in _bossActors.Values) {
                EntityRef refs;
                if (actor == null || !_entities.TryGetValue(actor.Id, out refs) ||
                    refs == null || !refs.IsBossLike) {
                    continue;
                }
                for (int i = 0; i < actor.Fsms.Count; i++) {
                    FsmGameObject[] vars = actor.Fsms[i].Fsm.Variables.GameObjectVariables;
                    for (int v = 0; v < vars.Length; v++) {
                        GameObject value = vars[v].Value;
                        if (value != null && players.Contains(value)) {
                            _retargeted.Add(vars[v]);
                        }
                    }
                }
            }
            // Also covers variables pointing at a player who has just left the room.
            foreach (FsmGameObject variable in _retargeted) {
                variable.Value = target;
            }
        }

        private void RestoreBossTargets() {
            if (_retargeted.Count == 0) {
                return;
            }
            try {
                if (HeroController.instance != null) {
                    foreach (FsmGameObject variable in _retargeted) {
                        variable.Value = HeroController.instance.gameObject;
                    }
                }
            } catch (Exception e) {
                LogErrorThrottled("restoring boss targets", e);
            }
            _retargeted.Clear();
        }

        #endregion

        #region Shared boss credit

        private void BossCreditTick(string scene, float now) {
            if (!_config.ShareBossCredit || now - _lastCreditPoll < CreditPollInterval) {
                return;
            }
            _lastCreditPoll = now;
            PollBossCredit(scene);
        }

        private void PollBossCredit(string scene) {
            // In the menu another save may be loaded: forget everything seen so far.
            if (string.IsNullOrEmpty(scene) || scene == "Menu_Title" || scene == "Quit_To_Menu") {
                _creditKnown = null;
                return;
            }
            PlayerData data = PlayerData.instance;
            if (data == null) {
                return;
            }
            bool first = _creditKnown == null;
            if (first) {
                _creditKnown = new HashSet<string>();
            }
            List<string> fresh = new List<string>();
            for (int i = 0; i < BossCreditFields.Length; i++) {
                if (data.GetBool(BossCreditFields[i]) && _creditKnown.Add(BossCreditFields[i]) && !first) {
                    fresh.Add(BossCreditFields[i]);
                }
            }
            if (fresh.Count == 0 || _sender == null || !IsNetworkReady()) {
                return;
            }
            BossCreditData packet = new BossCreditData();
            packet.SceneName = scene;
            packet.Fields = fresh;
            _sender.SendCollectionData<BossCreditData>(C2SPacketId.BossCredit, packet);
        }

        private void OnBossCredit(BossCreditData packet) {
            try {
                PlayerData data = PlayerData.instance;
                if (packet == null || data == null || !_config.ShareBossCredit || _creditKnown == null ||
                    GetActiveSceneName() == "Menu_Title") {
                    return;
                }
                for (int i = 0; i < packet.Fields.Count; i++) {
                    string field = packet.Fields[i];
                    if (Array.IndexOf(BossCreditFields, field) < 0) {
                        continue;
                    }
                    _creditKnown.Add(field); // do not echo it back
                    if (!data.GetBool(field)) {
                        data.SetBool(field, true);
                        _log.Info("[HpSync] Shared boss credit: " + field + " (" + packet.SceneName + ")");
                    }
                }
            } catch (Exception e) {
                LogErrorThrottled("applying boss credit", e);
            }
        }

        #endregion

        #region Warrior ghost start and Hornet barbs

        private const byte SignalGhostStarted = 1;
        private const byte SignalBarbBroken = 2;
        private const float GhostAnnounceInterval = 2f;
        private const float BarbMatchDistance = 2f;

        private readonly HashSet<ulong> _ghostSeen = new HashSet<ulong>();
        private readonly HashSet<Fsm> _barbFsms = new HashSet<Fsm>();
        private readonly HashSet<string> _traced = new HashSet<string>();
        private float _lastGhostAnnounce = -999f;
        private bool _applyingRemoteBarb;

        private void ClearSignalState() {
            _ghostSeen.Clear();
            _barbFsms.Clear();
            _traced.Clear();
            _lastGhostAnnounce = -999f;
        }

        private void SendSignal(byte kind, string name, string fsm, string state, float x, float y) {
            if (_sender == null || !IsNetworkReady() || _sceneMemberCount <= 1) {
                return;
            }
            CoopSignalData packet = new CoopSignalData();
            packet.Kind = kind;
            packet.SceneName = _lastSceneName;
            packet.Name = name;
            packet.Fsm = fsm;
            packet.State = state;
            packet.X = x;
            packet.Y = y;
            _sender.SendCollectionData<CoopSignalData>(C2SPacketId.CoopSignal, packet);
        }

        /// <summary>A dream-nailed warrior appears only for the player who hit the corpse.</summary>
        private void GhostStartTick(string scene, float now) {
            if (!_config.SyncGhostStart || scene.StartsWith("GG_", StringComparison.Ordinal) ||
                now - _lastGhostAnnounce < GhostAnnounceInterval) {
                return;
            }
            _lastGhostAnnounce = now;
            foreach (KeyValuePair<ulong, EntityRef> pair in _entities) {
                EntityRef refs = pair.Value;
                if (refs == null || refs.Hm == null || refs.Name == null || refs.Hm.isDead ||
                    !refs.Name.StartsWith("Ghost Warrior", StringComparison.Ordinal) ||
                    !refs.Hm.gameObject.activeInHierarchy) {
                    continue;
                }
                _ghostSeen.Add(pair.Key);
                SendSignal(SignalGhostStarted, pair.Key.ToString(), string.Empty, string.Empty, 0f, 0f);
            }
        }

        private void StartRemoteGhost(ulong id) {
            if (!_config.SyncGhostStart || _ghostSeen.Contains(id)) {
                return;
            }
            for (int s = 0; s < UnityEngine.SceneManagement.SceneManager.sceneCount; s++) {
                UnityEngine.SceneManagement.Scene scene =
                    UnityEngine.SceneManagement.SceneManager.GetSceneAt(s);
                if (!scene.isLoaded) {
                    continue;
                }
                GameObject[] roots = scene.GetRootGameObjects();
                for (int r = 0; r < roots.Length; r++) {
                    HealthManager[] managers = roots[r].GetComponentsInChildren<HealthManager>(true);
                    for (int i = 0; i < managers.Length; i++) {
                        GameObject go = managers[i].gameObject;
                        if (!go.name.StartsWith("Ghost Warrior", StringComparison.Ordinal) ||
                            ComputeEntityId(scene.name, BuildEntityPath(go.transform, roots)) != id) {
                            continue;
                        }
                        _ghostSeen.Add(id);
                        // Activate from the top so parents are awake before their children.
                        List<GameObject> chain = new List<GameObject>();
                        for (Transform t = go.transform; t != null; t = t.parent) {
                            chain.Add(t.gameObject);
                        }
                        for (int c = chain.Count - 1; c >= 0; c--) {
                            if (!chain[c].activeSelf) {
                                _log.Info("[HpSync] ghost start: activating " + chain[c].name);
                                chain[c].SetActive(true);
                            }
                        }
                        RequestOnDemandRefresh();
                        return;
                    }
                }
            }
            _ghostSeen.Add(id);
            _log.Warn("[HpSync] ghost start: the warrior object was not found in " + _lastSceneName);
        }

        private static string BaseName(GameObject go) {
            int clone = go.name.IndexOf('(');
            return (clone > 0 ? go.name.Substring(0, clone) : go.name).Trim();
        }

        private static bool LooksBroken(string state) {
            string text = state.ToLowerInvariant();
            return text.Contains("break") || text.Contains("broke") || text.Contains("destroy") ||
                   text.Contains("dead") || text.Contains("hit");
        }

        private void CoopObserveState(FsmState state) {
            if (state == null || state.Fsm == null || _config == null || _lastSceneName == null) {
                return;
            }
            bool hornet = _lastSceneName.IndexOf("Hornet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          _lastSceneName == "Deepnest_East_Hornet";
            GameObject go = state.Fsm.GameObject;
            if (go == null || string.IsNullOrEmpty(state.Name)) {
                return;
            }
            bool barb = go.name.IndexOf("barb", StringComparison.OrdinalIgnoreCase) >= 0;
            // Diagnostics: list every distinct object/state once, to learn real names.
            if (_config.VerboseLogging && (hornet || barb) && _traced.Count < 600) {
                string line = "object=" + BaseName(go) + " fsm=" + state.Fsm.Name +
                              " state=" + state.Name;
                if (_traced.Add(line)) {
                    _log.Info("[HpSync] trace scene=" + _lastSceneName + " " + line);
                }
            }
            if (!barb || !_config.SyncHornetBarbs) {
                return;
            }
            _barbFsms.Add(state.Fsm);
            if (!_applyingRemoteBarb && LooksBroken(state.Name)) {
                Vector3 p = go.transform.position;
                SendSignal(SignalBarbBroken, BaseName(go), state.Fsm.Name, state.Name, p.x, p.y);
            }
        }

        private void BreakRemoteBarb(CoopSignalData data) {
            if (!_config.SyncHornetBarbs || !LooksBroken(data.State)) {
                return;
            }
            Fsm best = null;
            float bestDistance = BarbMatchDistance * BarbMatchDistance;
            foreach (Fsm fsm in _barbFsms) {
                GameObject go = fsm.GameObject;
                if (go == null || !go.activeInHierarchy || fsm.Name != data.Fsm ||
                    BaseName(go) != data.Name) {
                    continue;
                }
                float dx = go.transform.position.x - data.X;
                float dy = go.transform.position.y - data.Y;
                if (dx * dx + dy * dy < bestDistance) {
                    bestDistance = dx * dx + dy * dy;
                    best = fsm;
                }
            }
            if (best == null || best.ActiveStateName == data.State ||
                best.GetState(data.State) == null) {
                return;
            }
            _applyingRemoteBarb = true;
            try {
                best.SetState(data.State);
            } finally {
                _applyingRemoteBarb = false;
            }
        }

        private void OnCoopSignal(CoopSignalData data) {
            try {
                if (data == null || data.SceneName != _lastSceneName) {
                    return;
                }
                ulong id;
                if (data.Kind == SignalGhostStarted && ulong.TryParse(data.Name, out id)) {
                    StartRemoteGhost(id);
                } else if (data.Kind == SignalBarbBroken) {
                    BreakRemoteBarb(data);
                }
            } catch (Exception e) {
                LogErrorThrottled("applying co-op signal", e);
            }
        }

        #endregion

        #region Lift call

        private ulong LeverId(Fsm lever) {
            GameObject go = lever.GameObject;
            return ComputeEntityId(go.scene.name,
                BuildEntityPath(go.transform, go.scene.GetRootGameObjects()));
        }

        /// <summary>A client hit a lever of a frozen lift: ask the host to pull it.</summary>
        private void RequestLiftCall(Fsm lever, FsmState toState) {
            float now = Time.unscaledTime;
            if (!_config.ClientLiftCall || toState == null || _sender == null ||
                now - _lastLiftCall < LiftCallInterval || HeroController.instance == null) {
                return;
            }
            Vector3 gap = HeroController.instance.transform.position - lever.GameObject.transform.position;
            if (gap.sqrMagnitude > LiftCallMaxDistance * LiftCallMaxDistance) {
                return;
            }
            _lastLiftCall = now;
            ElevatorCallData packet = new ElevatorCallData();
            packet.SceneName = _lastSceneName;
            packet.LeverId = LeverId(lever);
            packet.ToState = toState.Name;
            _sender.SendCollectionData<ElevatorCallData>(C2SPacketId.ElevatorCall, packet);
        }

        private void OnElevatorCall(ElevatorCallData packet) {
            try {
                if (packet == null || !_hostKnown || !_isHost || !_config.ClientLiftCall ||
                    packet.SceneName != _lastSceneName) {
                    return;
                }
                foreach (Fsm lever in _elevatorLeverFsms.Keys) {
                    if (LeverId(lever) == packet.LeverId) {
                        if (lever.ActiveStateName == "Idle" && lever.GetState(packet.ToState) != null) {
                            lever.SetState(packet.ToState);
                        }
                        return;
                    }
                }
            } catch (Exception e) {
                LogErrorThrottled("calling lift for a client", e);
            }
        }

        #endregion
    }
}
