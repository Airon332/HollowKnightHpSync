using System;

namespace HpSync {
    /// <summary>
    /// Shared identity of the client and server addons. HKMP matches networked addons
    /// between client and server by (Name, Version), so both sides must use these values.
    /// </summary>
    public static class AddonInfo {
        public const string Name = "HpSync";
        public const string Version = "1.8.0";
    }

    /// <summary>
    /// Packet IDs for data sent from the client to the server.
    /// Numeric order is part of the wire protocol.
    /// </summary>
    public enum C2SPacketId {
        DamageRequest = 0,
        HpSnapshot = 1,
        SceneRegister = 2,
        BossFrame = 3,
        BossEvent = 4,
        EncounterStartRequest = 5,
        EncounterStateUpdate = 6,
        EncounterRewardReport = 7,
        ElevatorFrame = 8,
        BossCredit = 9,
        ElevatorCall = 10,
        CoopSignal = 11
    }

    /// <summary>
    /// Packet IDs for data sent from the server to the clients.
    /// Numeric order is part of the wire protocol.
    /// </summary>
    public enum S2CPacketId {
        DamageRequest = 0,
        HpSnapshot = 1,
        SceneState = 2,
        BossFrame = 3,
        BossEvent = 4,
        EncounterStartRequest = 5,
        EncounterState = 6,
        EncounterReward = 7,
        ElevatorFrame = 8,
        BossCredit = 9,
        ElevatorCall = 10,
        CoopSignal = 11
    }
}
