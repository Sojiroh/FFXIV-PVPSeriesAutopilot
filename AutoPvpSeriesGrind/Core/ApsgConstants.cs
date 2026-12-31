namespace AutoPvpSeriesGrind.Core;

internal static class ApsgConstants
{
    public const string PrimaryCommand = "/psa";
    public const string AliasCommand = "/pvpautopilot";

    public const string LogPrefix = "[PSA]";

    // Crystalline Conflict objective, matched by BNpcName row id: the row carries a separate name per
    // client language, so comparing against the English text finds nothing on a non-English client.
    public const uint TacticalCrystalNameId = 11350;

    public const int SaveThrottleMs = 500;

    internal static class CrystallineConflict
    {
        public const int MatchLengthSec = 300;

        public const int IntroBandUpperSec = 32;
        public const int IntroBandLowerSec = 1;
        public const int GateOpenSec = 100;
        public const int BaselineMovedThresholdSec = 10;
    }

    internal static class ThrottleKeys
    {
        public const string Save = "AutoPvpSeriesGrind.Save";
    }

    internal static class AddonNames
    {
        public const string MatchResults = "MKSRecord"; // PvP results screen
        public const string FrontlineResults = "FrontlineRecord";
        public const string SelectYesno = "SelectYesno"; // generic yes/no confirm (e.g. logout)
        public const string DutyReady = "ContentsFinderConfirm"; // "Duty Ready" popup with the Commence button
    }

    // ClassJob.Role ids; used to pick a combat posture for the local player.
    internal static class JobRoles
    {
        public const int Tank = 1;
        public const int MeleeDps = 2;
        public const int RangedDps = 3; // physical + caster ranged
        public const int Healer = 4;
    }

    internal static class GeneralActions
    {
        public const uint Jump = 2;
        public const uint MountRoulette = 9;
        public const uint Dismount = 23;
    }

    internal static class GameCommands
    {
        public const string ClearSignOnSelf = "/mk clear <me>";

        // Default emotes only; reward emotes the account may not own fail silently.
        public static readonly string[] GreetEmotes = ["/wave", "/cheer", "/salute", "/thumbsup", "/joy", "/stretch"];

        public const string Logout = "/logout";
        public const string CloseGame = "/xlkill";
    }

    // Sent to Dalamud's command manager, not to game chat. Henched presses skills on the current target and
    // leaves targeting to the caller; Auto lets RSR pick targets too.
    internal static class RotationSolverCommands
    {
        public const string PressOnly = "/rotation Henched";
        public const string PressAndTarget = "/rotation Auto";
        public const string Off = "/rotation Off";
    }

    internal static class LifestreamCommands
    {
        public const string ReturnToInn = "inn";
    }

    internal static class IpcGates
    {
        public const string NavGetMeshStatus = "MappingTheRealm.GetMeshStatus";
        public const string NavIsMoving = "MappingTheRealm.IsMoving";
        public const string NavIsPathing = "MappingTheRealm.IsPathing";
        public const string NavNearestPointOnMesh = "MappingTheRealm.GetNearestPointOnMesh";
        public const string NavCalculateWalkingPath = "MappingTheRealm.CalculateWalkingPath";
        public const string NavMoveAlongPath = "MappingTheRealm.MoveAlongPath";
        public const string NavMoveTo = "MappingTheRealm.MoveToWithOptions";
        public const string NavStop = "MappingTheRealm.Stop";

        public const string LifestreamExecuteCommand = "Lifestream.ExecuteCommand";
        public const string LifestreamIsBusy = "Lifestream.IsBusy";

        public const string RotationSolverActive = "RotationSolverReborn.AutorotationActive";
    }
}
