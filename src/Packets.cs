using System;
using System.Collections.Generic;
using Hkmp.Networking.Packet;

namespace HpSync {
    /// <summary>
    /// The serializable part of a HitInstance. Source is intentionally omitted: the host
    /// substitutes the remote player object (or a safe fallback) before applying the hit.
    /// Direction is stored as a final, precomputed angle so the host does not need the
    /// original attacker transform.
    /// </summary>
    public struct HitPayload {
        public int AttackType;
        public int DamageDealt;
        public float Direction;
        public bool IgnoreInvulnerable;
        public float MagnitudeMultiplier;
        public float MoveAngle;
        public bool MoveDirection;
        public float Multiplier;
        public int SpecialType;
        public bool IsExtraDamage;

        public void Write(IPacket packet) {
            packet.Write(AttackType);
            packet.Write(DamageDealt);
            packet.Write(Direction);
            packet.Write(IgnoreInvulnerable);
            packet.Write(MagnitudeMultiplier);
            packet.Write(MoveAngle);
            packet.Write(MoveDirection);
            packet.Write(Multiplier);
            packet.Write(SpecialType);
            packet.Write(IsExtraDamage);
        }

        public static HitPayload Read(IPacket packet) {
            HitPayload result = new HitPayload();
            result.AttackType = packet.ReadInt();
            result.DamageDealt = packet.ReadInt();
            result.Direction = packet.ReadFloat();
            result.IgnoreInvulnerable = packet.ReadBool();
            result.MagnitudeMultiplier = packet.ReadFloat();
            result.MoveAngle = packet.ReadFloat();
            result.MoveDirection = packet.ReadBool();
            result.Multiplier = packet.ReadFloat();
            result.SpecialType = packet.ReadInt();
            result.IsExtraDamage = packet.ReadBool();
            return result;
        }
    }

    /// <summary>
    /// Client -> server -> scene host: "this player hit entity X".
    /// The server fills in SenderId and forwards the request only to the current host of
    /// the sender's scene. EntityId is a stable 64-bit hash of the scene and the enemy's
    /// hierarchy path (see ClientSyncEngine.ComputeEntityId).
    /// </summary>
    public class DamageRequestData : IPacketData {
        public ulong EntityId;
        public ushort SenderId;
        public string SceneName;
        public bool IsExtra;
        public int ExtraDamage;
        public HitPayload Hit;

        public DamageRequestData() {
            SceneName = string.Empty;
            Hit = new HitPayload();
        }

        public bool IsReliable {
            get { return true; }
        }

        public bool DropReliableDataIfNewerExists {
            get { return false; }
        }

        public void WriteData(IPacket packet) {
            packet.Write(EntityId);
            packet.Write(SenderId);
            packet.Write(SceneName ?? string.Empty);
            packet.Write(IsExtra);
            packet.Write(ExtraDamage);
            Hit.Write(packet);
        }

        public void ReadData(IPacket packet) {
            EntityId = packet.ReadULong();
            SenderId = packet.ReadUShort();
            SceneName = packet.ReadString(128);
            IsExtra = packet.ReadBool();
            ExtraDamage = packet.ReadInt();
            Hit = HitPayload.Read(packet);
        }
    }

    public struct HpEntry {
        public ulong Id;
        public int Hp;
        public bool IsDead;
    }

    /// <summary>
    /// Scene host -> server -> other clients in the scene: full authoritative HP table
    /// for all synced entities. The server accepts snapshots only from the current scene
    /// host and relays them as single data, so a newer snapshot overwrites an older
    /// pending one.
    /// </summary>
    public class HpSnapshotData : IPacketData {
        public ushort SenderId;
        public uint Sequence;
        public string SceneName;
        public List<HpEntry> Items;

        public HpSnapshotData() {
            SceneName = string.Empty;
            Items = new List<HpEntry>();
        }

        public bool IsReliable {
            get { return true; }
        }

        public bool DropReliableDataIfNewerExists {
            get { return true; }
        }

        public void WriteData(IPacket packet) {
            packet.Write(SceneName ?? string.Empty);
            packet.Write(SenderId);
            packet.Write(Sequence);
            List<HpEntry> items = Items;
            int count = items == null ? 0 : items.Count;
            if (count > ushort.MaxValue) {
                count = ushort.MaxValue;
            }
            packet.Write((ushort)count);
            for (int i = 0; i < count; i++) {
                HpEntry entry = items[i];
                int hp = entry.Hp < 0 ? 0 : entry.Hp;
                packet.Write(entry.Id);
                packet.Write(hp);
                packet.Write(entry.IsDead || hp == 0);
            }
        }

        public void ReadData(IPacket packet) {
            SceneName = packet.ReadString(128);
            SenderId = packet.ReadUShort();
            Sequence = packet.ReadUInt();
            int count = packet.ReadUShort();
            // A sane scene never has thousands of synced entities. Refuse absurd counts
            // instead of allocating for them.
            if (count > 4096) {
                throw new InvalidOperationException("HpSync snapshot has too many entries: " + count);
            }
            List<HpEntry> items = new List<HpEntry>(count);
            for (int i = 0; i < count; i++) {
                HpEntry entry = new HpEntry();
                entry.Id = packet.ReadULong();
                int hp = packet.ReadInt();
                entry.Hp = hp < 0 ? 0 : hp;
                bool dead = packet.ReadBool();
                entry.IsDead = dead || entry.Hp == 0;
                items.Add(entry);
            }
            Items = items;
        }
    }

    /// <summary>
    /// One PlayMaker variable value replicated at a boss FSM state change.
    /// Kind: 1 float, 2 int, 3 bool, 4 string, 5 vector2, 6 vector3, 7 color, 8 quaternion.
    /// </summary>
    public struct BossVarEntry {
        public byte Kind;
        public string Name;
        public float F1;
        public float F2;
        public float F3;
        public float F4;
        public int I1;
        public string S1;

        public void Write(IPacket packet) {
            packet.Write(Kind);
            packet.Write(Name ?? string.Empty);
            packet.Write(F1);
            packet.Write(F2);
            packet.Write(F3);
            packet.Write(F4);
            packet.Write(I1);
            packet.Write(S1 ?? string.Empty);
        }

        public static BossVarEntry Read(IPacket packet) {
            BossVarEntry result = new BossVarEntry();
            result.Kind = packet.ReadByte();
            result.Name = packet.ReadString(96);
            result.F1 = packet.ReadFloat();
            result.F2 = packet.ReadFloat();
            result.F3 = packet.ReadFloat();
            result.F4 = packet.ReadFloat();
            result.I1 = packet.ReadInt();
            result.S1 = packet.ReadString(256);
            return result;
        }
    }

    public struct BossTransformEntry {
        public ulong Id;
        public float X;
        public float Y;
        public float VelocityX;
        public float VelocityY;
        public float RotationZ;
        public float ScaleX;

        public void Write(IPacket packet) {
            packet.Write(Id);
            packet.Write(X);
            packet.Write(Y);
            packet.Write(VelocityX);
            packet.Write(VelocityY);
            packet.Write(RotationZ);
            packet.Write(ScaleX);
        }

        public static BossTransformEntry Read(IPacket packet) {
            BossTransformEntry result = new BossTransformEntry();
            result.Id = packet.ReadULong();
            result.X = packet.ReadFloat();
            result.Y = packet.ReadFloat();
            result.VelocityX = packet.ReadFloat();
            result.VelocityY = packet.ReadFloat();
            result.RotationZ = packet.ReadFloat();
            result.ScaleX = packet.ReadFloat();
            return result;
        }
    }

    public struct BossFsmStateEntry {
        public ulong Id;
        public uint StateVersion;
        public string FsmKey;
        public string StateName;

        public void Write(IPacket packet) {
            packet.Write(Id);
            packet.Write(StateVersion);
            packet.Write(FsmKey ?? string.Empty);
            packet.Write(StateName ?? string.Empty);
        }

        public static BossFsmStateEntry Read(IPacket packet) {
            BossFsmStateEntry result = new BossFsmStateEntry();
            result.Id = packet.ReadULong();
            result.StateVersion = packet.ReadUInt();
            result.FsmKey = packet.ReadString(256);
            result.StateName = packet.ReadString(128);
            return result;
        }
    }

    /// <summary>
    /// Scene host -> server -> other clients: periodic boss transforms and current FSM
    /// states. Unreliable and always sent (not single-overwrite): a lost frame is replaced
    /// by the next one, while state changes have their own reliable packet below.
    /// </summary>
    public class BossFrameData : IPacketData {
        public string SceneName;
        public ushort SenderId;
        public uint Sequence;
        public List<BossTransformEntry> Transforms;
        public List<BossFsmStateEntry> FsmStates;

        public BossFrameData() {
            SceneName = string.Empty;
            Transforms = new List<BossTransformEntry>();
            FsmStates = new List<BossFsmStateEntry>();
        }

        public bool IsReliable {
            get { return false; }
        }

        public bool DropReliableDataIfNewerExists {
            get { return false; }
        }

        public void WriteData(IPacket packet) {
            packet.Write(SceneName ?? string.Empty);
            packet.Write(SenderId);
            packet.Write(Sequence);
            List<BossTransformEntry> transforms = Transforms;
            int transformCount = transforms == null ? 0 : transforms.Count;
            if (transformCount > 64) {
                transformCount = 64;
            }
            packet.Write((ushort)transformCount);
            for (int i = 0; i < transformCount; i++) {
                transforms[i].Write(packet);
            }
            List<BossFsmStateEntry> states = FsmStates;
            int stateCount = states == null ? 0 : states.Count;
            if (stateCount > 256) {
                stateCount = 256;
            }
            packet.Write((ushort)stateCount);
            for (int i = 0; i < stateCount; i++) {
                states[i].Write(packet);
            }
        }

        public void ReadData(IPacket packet) {
            SceneName = packet.ReadString(128);
            SenderId = packet.ReadUShort();
            Sequence = packet.ReadUInt();
            int transformCount = packet.ReadUShort();
            if (transformCount > 64) {
                throw new InvalidOperationException("HpSync boss frame has too many transforms: " + transformCount);
            }
            List<BossTransformEntry> transforms = new List<BossTransformEntry>(transformCount);
            for (int i = 0; i < transformCount; i++) {
                transforms.Add(BossTransformEntry.Read(packet));
            }
            int stateCount = packet.ReadUShort();
            if (stateCount > 256) {
                throw new InvalidOperationException("HpSync boss frame has too many FSM states: " + stateCount);
            }
            List<BossFsmStateEntry> states = new List<BossFsmStateEntry>(stateCount);
            for (int i = 0; i < stateCount; i++) {
                states.Add(BossFsmStateEntry.Read(packet));
            }
            Transforms = transforms;
            FsmStates = states;
        }
    }

    /// <summary>
    /// Scene host -> server -> other clients: a single PlayMaker state entry captured on
    /// the authoritative boss copy, together with primitive FSM variables sampled after
    /// the state action had a chance to run. Reliable and ordered.
    /// </summary>
    public class BossEventData : IPacketData {
        public string SceneName;
        public ushort SenderId;
        public uint Sequence;
        public ulong EntityId;
        public uint StateVersion;
        public string FsmKey;
        public string StateName;
        public bool IsSnapshot;
        public List<BossVarEntry> Variables;

        public BossEventData() {
            SceneName = string.Empty;
            FsmKey = string.Empty;
            StateName = string.Empty;
            Variables = new List<BossVarEntry>();
        }

        public bool IsReliable {
            get { return true; }
        }

        public bool DropReliableDataIfNewerExists {
            get { return false; }
        }

        public void WriteData(IPacket packet) {
            packet.Write(SceneName ?? string.Empty);
            packet.Write(SenderId);
            packet.Write(Sequence);
            packet.Write(EntityId);
            packet.Write(StateVersion);
            packet.Write(FsmKey ?? string.Empty);
            packet.Write(StateName ?? string.Empty);
            packet.Write(IsSnapshot);
            List<BossVarEntry> vars = Variables;
            int count = vars == null ? 0 : vars.Count;
            if (count > 512) {
                count = 512;
            }
            packet.Write((ushort)count);
            for (int i = 0; i < count; i++) {
                vars[i].Write(packet);
            }
        }

        public void ReadData(IPacket packet) {
            SceneName = packet.ReadString(128);
            SenderId = packet.ReadUShort();
            Sequence = packet.ReadUInt();
            EntityId = packet.ReadULong();
            StateVersion = packet.ReadUInt();
            FsmKey = packet.ReadString(256);
            StateName = packet.ReadString(128);
            IsSnapshot = packet.ReadBool();
            int count = packet.ReadUShort();
            if (count > 512) {
                throw new InvalidOperationException("HpSync boss event has too many variables: " + count);
            }
            List<BossVarEntry> vars = new List<BossVarEntry>(count);
            for (int i = 0; i < count; i++) {
                vars.Add(BossVarEntry.Read(packet));
            }
            Variables = vars;
        }
    }

    public struct ElevatorTransformEntry {
        public ulong Id;
        public float Y;
        public float VelocityY;
        // 0 = moving/transient, 1 = Up, 2 = Down, 3 = Idle, 4 = Bot.
        public byte StateKind;

        public void Write(IPacket packet) {
            packet.Write(Id);
            packet.Write(Y);
            packet.Write(VelocityY);
            packet.Write(StateKind);
        }

        public static ElevatorTransformEntry Read(IPacket packet) {
            ElevatorTransformEntry result = new ElevatorTransformEntry();
            result.Id = packet.ReadULong();
            result.Y = packet.ReadFloat();
            result.VelocityY = packet.ReadFloat();
            result.StateKind = packet.ReadByte();
            return result;
        }
    }

    /// <summary>
    /// Scene host -> server -> other clients in the scene: periodic positions of the
    /// vertical lift platforms in the host's current scene. Unreliable: a lost frame is
    /// replaced by the next one 50 ms later. StateKind only tells a frozen client which
    /// neutral lift state (Up/Down/Idle/Bot) matches the host's current endpoint.
    /// </summary>
    public class ElevatorFrameData : IPacketData {
        public string SceneName;
        public ushort SenderId;
        public uint Sequence;
        public List<ElevatorTransformEntry> Elevators;

        public ElevatorFrameData() {
            SceneName = string.Empty;
            Elevators = new List<ElevatorTransformEntry>();
        }

        public bool IsReliable {
            get { return false; }
        }

        public bool DropReliableDataIfNewerExists {
            get { return false; }
        }

        public void WriteData(IPacket packet) {
            packet.Write(SceneName ?? string.Empty);
            packet.Write(SenderId);
            packet.Write(Sequence);
            List<ElevatorTransformEntry> elevators = Elevators;
            int count = elevators == null ? 0 : elevators.Count;
            if (count > 32) {
                count = 32;
            }
            packet.Write((ushort)count);
            for (int i = 0; i < count; i++) {
                elevators[i].Write(packet);
            }
        }

        public void ReadData(IPacket packet) {
            SceneName = packet.ReadString(128);
            SenderId = packet.ReadUShort();
            Sequence = packet.ReadUInt();
            int count = packet.ReadUShort();
            if (count > 32) {
                throw new InvalidOperationException("HpSync elevator frame has too many elevators: " + count);
            }
            List<ElevatorTransformEntry> elevators = new List<ElevatorTransformEntry>(count);
            for (int i = 0; i < count; i++) {
                elevators.Add(ElevatorTransformEntry.Read(packet));
            }
            Elevators = elevators;
        }
    }

    /// <summary>Victory flags newly set in the sender's save.</summary>
    public class BossCreditData : IPacketData {
        public string SceneName = string.Empty;
        public List<string> Fields = new List<string>();

        public bool IsReliable { get { return true; } }
        public bool DropReliableDataIfNewerExists { get { return false; } }

        public void WriteData(IPacket packet) {
            packet.Write(SceneName ?? string.Empty);
            int count = Math.Min(Fields.Count, 64);
            packet.Write((byte)count);
            for (int i = 0; i < count; i++) {
                packet.Write(Fields[i]);
            }
        }

        public void ReadData(IPacket packet) {
            SceneName = packet.ReadString(128);
            int count = packet.ReadByte();
            Fields = new List<string>();
            for (int i = 0; i < count; i++) {
                Fields.Add(packet.ReadString(64));
            }
        }
    }

    /// <summary>Client -> server -> host: pull this lift lever for me.</summary>
    public class ElevatorCallData : IPacketData {
        public string SceneName = string.Empty;
        public ulong LeverId;
        public string ToState = string.Empty;

        public bool IsReliable { get { return true; } }
        public bool DropReliableDataIfNewerExists { get { return false; } }

        public void WriteData(IPacket packet) {
            packet.Write(SceneName ?? string.Empty);
            packet.Write(LeverId);
            packet.Write(ToState ?? string.Empty);
        }

        public void ReadData(IPacket packet) {
            SceneName = packet.ReadString(128);
            LeverId = packet.ReadULong();
            ToState = packet.ReadString(128);
        }
    }

    /// <summary>Small one-off co-op notification, relayed to the others in the room.</summary>
    public class CoopSignalData : IPacketData {
        public byte Kind;
        public string SceneName = string.Empty;
        public string Name = string.Empty;
        public string Fsm = string.Empty;
        public string State = string.Empty;
        public float X;
        public float Y;

        public bool IsReliable { get { return true; } }
        public bool DropReliableDataIfNewerExists { get { return false; } }

        public void WriteData(IPacket packet) {
            packet.Write(Kind);
            packet.Write(SceneName ?? string.Empty);
            packet.Write(Name ?? string.Empty);
            packet.Write(Fsm ?? string.Empty);
            packet.Write(State ?? string.Empty);
            packet.Write(X);
            packet.Write(Y);
        }

        public void ReadData(IPacket packet) {
            Kind = packet.ReadByte();
            SceneName = packet.ReadString(128);
            Name = packet.ReadString(128);
            Fsm = packet.ReadString(128);
            State = packet.ReadString(128);
            X = packet.ReadFloat();
            Y = packet.ReadFloat();
        }
    }

    /// <summary>
    /// Client -> server: "I am now in this scene, please tell me whether I am its HP sync
    /// host". Sent on connection, on every scene change, and periodically as a safety net.
    /// </summary>
    public class SceneRegisterData : IPacketData {
        public string SceneName;

        public SceneRegisterData() {
            SceneName = string.Empty;
        }

        public bool IsReliable {
            get { return true; }
        }

        public bool DropReliableDataIfNewerExists {
            get { return false; }
        }

        public void WriteData(IPacket packet) {
            packet.Write(SceneName ?? string.Empty);
        }

        public void ReadData(IPacket packet) {
            SceneName = packet.ReadString(128);
        }
    }

    /// <summary>
    /// Server -> client: authoritative host assignment for the client's current scene.
    /// The server picks the lowest player ID among players in that scene. IsHost is
    /// computed separately for each recipient. MemberCount lets an existing host notice
    /// that a player joined and send a fresh snapshot immediately.
    /// </summary>
    public class SceneStateData : IPacketData {
        public string SceneName;
        public ushort HostId;
        public bool IsHost;
        public int MemberCount;

        public SceneStateData() {
            SceneName = string.Empty;
        }

        public bool IsReliable {
            get { return true; }
        }

        public bool DropReliableDataIfNewerExists {
            get { return true; }
        }

        public void WriteData(IPacket packet) {
            packet.Write(SceneName ?? string.Empty);
            packet.Write(HostId);
            packet.Write(IsHost);
            packet.Write(MemberCount);
        }

        public void ReadData(IPacket packet) {
            SceneName = packet.ReadString(128);
            HostId = packet.ReadUShort();
            IsHost = packet.ReadBool();
            MemberCount = packet.ReadInt();
        }
    }

    /// <summary>
    /// Client -> server -> scene host: "somebody started this boss encounter". The server
    /// validates the sender's scene, fills SenderId and forwards the request only to the
    /// current host of that scene. A host that receives it starts the encounter locally.
    /// </summary>
    public class EncounterStartRequestData : IPacketData {
        public string SceneName;
        public string BossKey;
        public ushort SenderId;

        public EncounterStartRequestData() {
            SceneName = string.Empty;
            BossKey = string.Empty;
        }

        public bool IsReliable {
            get { return true; }
        }

        public bool DropReliableDataIfNewerExists {
            get { return false; }
        }

        public void WriteData(IPacket packet) {
            packet.Write(SceneName ?? string.Empty);
            packet.Write(SenderId);
            packet.Write(BossKey ?? string.Empty);
        }

        public void ReadData(IPacket packet) {
            SceneName = packet.ReadString(128);
            SenderId = packet.ReadUShort();
            BossKey = packet.ReadString(64);
        }
    }

    /// <summary>
    /// Host -> server (Active=true/false) and server -> all clients: authoritative state of
    /// a boss encounter. Active=true locks the boss scene for other players. Active=false
    /// with Cleared=true is the final victory report; on that report the server rewards all
    /// recorded participants and unlocks the scene. Version is assigned by the server.
    /// </summary>
    public class EncounterStateData : IPacketData {
        public string SceneName;
        public string BossKey;
        public ushort SenderId;
        public uint Version;
        public bool Active;
        public bool Cleared;
        public byte RewardKind;
        public ushort ParticipantCount;

        public EncounterStateData() {
            SceneName = string.Empty;
            BossKey = string.Empty;
        }

        public bool IsReliable {
            get { return true; }
        }

        public bool DropReliableDataIfNewerExists {
            get { return true; }
        }

        public void WriteData(IPacket packet) {
            packet.Write(SceneName ?? string.Empty);
            packet.Write(BossKey ?? string.Empty);
            packet.Write(SenderId);
            packet.Write(Version);
            packet.Write(Active);
            packet.Write(Cleared);
            packet.Write(RewardKind);
            packet.Write(ParticipantCount);
        }

        public void ReadData(IPacket packet) {
            SceneName = packet.ReadString(128);
            BossKey = packet.ReadString(64);
            SenderId = packet.ReadUShort();
            Version = packet.ReadUInt();
            Active = packet.ReadBool();
            Cleared = packet.ReadBool();
            RewardKind = packet.ReadByte();
            ParticipantCount = packet.ReadUShort();
        }
    }

    /// <summary>
    /// Server -> participant: grants boss kill credit even if that player died, respawned
    /// outside the arena and therefore no longer receives the boss HP/FSM updates.
    /// </summary>
    public class EncounterRewardData : IPacketData {
        public string SceneName;
        public string BossKey;
        public uint Version;
        public byte RewardKind;

        public EncounterRewardData() {
            SceneName = string.Empty;
            BossKey = string.Empty;
        }

        public bool IsReliable {
            get { return true; }
        }

        public bool DropReliableDataIfNewerExists {
            get { return false; }
        }

        public void WriteData(IPacket packet) {
            packet.Write(SceneName ?? string.Empty);
            packet.Write(BossKey ?? string.Empty);
            packet.Write(Version);
            packet.Write(RewardKind);
        }

        public void ReadData(IPacket packet) {
            SceneName = packet.ReadString(128);
            BossKey = packet.ReadString(64);
            Version = packet.ReadUInt();
            RewardKind = packet.ReadByte();
        }
    }
}
