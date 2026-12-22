using AutoPvpSeriesGrind.Core.Combat;
using AutoPvpSeriesGrind.Core.Game;
using AutoPvpSeriesGrind.Core.Ipc;
using AutoPvpSeriesGrind.Core.Rotation;
using AutoPvpSeriesGrind.Core.Util;
using Dalamud.Game.ClientState.Conditions;
using ECommons.DalamudServices;
using ECommons.GameHelpers;
using System.Numerics;
using static AutoPvpSeriesGrind.Core.ApsgConstants;

namespace AutoPvpSeriesGrind.Core.Tasks;

internal sealed partial class AutoPvpSeries
{
    private const float CrystalEngageRadiusYalms = 10f;
    private const float LegacyCrystalStopRange = 1.5f;

    private const float SpawnExitArrivalRange = 3.5f;
    private const float ObjectiveFallbackStopRange = 3f;
    private const int SpawnExitTimeoutMs = 8000;
    private const float RespawnMinTravelYalms = 30f;
    private const int RespawnHesitationReactions = 4;
    private const float GateSnapExtentXZ = 1f;
    private const float GateSnapExtentY = 1.5f;
    private const float GateSnapToleranceYalms = 1f;
    private const int OvertimeZeroTimerMs = 2000;
    private const float MovingTeamEnemyNearYalms = 25f;

    private void TickLiveMatch()
    {
        if (Svc.Condition[ConditionFlag.PilotingMech])
        {
            movement.Stop();
            BrainTelemetry.RecordStatus(MatchState.Capture(), MoveKind.Hold, "piloting a mech: manual vehicle control", Posture.Hold);
            return;
        }
        if (TrackSteering())
        {
            TickPlayerSteering();
            return;
        }

        if (matchType.IsLargeScale())
        {
            TickFrontlineLive();
            return;
        }

        rotation.TickDeathAndRespawn();
        if (IsDead())
        {
            movement.Stop();
            movement.OnDeath();
            matchFlow.MovementHeldUntilMs = 0;
            matchFlow.LeftSpawn = false;
            matchFlow.LeaveSpawnStartedAtMs = 0;
            matchFlow.AwaitingRespawnExit = true;
            BrainTelemetry.RecordStatus(MatchState.Capture(), MoveKind.Retreat, "dead, waiting to respawn", Posture.Retreat);
            return;
        }

        brain.ObserveHp(MatchState.SelfHpFraction());
        ScheduleRespawnExit();
        signClearer.Tick();

        var territory = Svc.ClientState.TerritoryType;

        if (MatchState.HasStatus(PvpStatuses.SpawnProtection))
        {
            MovementExecutor.EnsureSprinting();
            matchFlow.RanSafetyMoveThisDuty = true;
            CaptureBasesAtSpawn(territory);
        }

        if (MatchState.LocalIsCasting())
        {
            rotation.TickCasting();
            if (!MatchState.LocalIsWalkCasting())
            {
                movement.Stop();
                matchFlow.MovementHeldUntilMs = 0;
                BrainTelemetry.RecordStatus(MatchState.Capture(), MoveKind.Hold, "wait: casting", Posture.Hold);
                return;
            }
        }

        if (!matchFlow.LeftSpawn && (HesitatingInSpawn() || !TryLeaveSpawn(territory)))
            return;

        if (settings.EnableBrain)
            RunBrainTick(territory);
        else
            LegacyCrystalMove();
    }

    private bool TrackSteering()
    {
        var steering = Plugin.Cfg.ManualMovement;
        if (steering == playerSteering)
        {
            return steering;
        }

        playerSteering = steering;
        movement.Stop();
        LogDiagnostic(steering
            ? "manual movement on -> you steer, the plugin keeps targeting and fighting"
            : "manual movement off -> the plugin steers again");
        return steering;
    }

    private void TickPlayerSteering()
    {
        rotation.TickDeathAndRespawn();
        if (IsDead())
        {
            if (matchType.IsLargeScale())
            {
                matchFlow.FrontlineDeathSpot ??= MatchState.PlayerPosition();
                TeamBrain.OnDeath();
            }
            matchFlow.MovementHeldUntilMs = 0;
            manual.Reset();
            BrainTelemetry.RecordStatus(MatchState.Capture(), MoveKind.Retreat, "dead, waiting to respawn", Posture.Retreat);
            return;
        }

        manual.ObserveHp(MatchState.SelfHpFraction());
        signClearer.Tick();
        var snapshot = MatchState.Capture();
        KeepAutopilotReady(snapshot.Self);
        if (MatchState.LocalIsCasting())
        {
            rotation.TickCasting();
            BrainTelemetry.RecordStatus(snapshot, MoveKind.Hold, "you steer, casting", Posture.Hold);
            return;
        }

        var targetId = manual.PickTarget(snapshot, settings.PicksTargets, settings.Targeting, MatchState.HostileTargetId());
        var moving = Player.IsMoving;
        var posture = moving ? Posture.Idle : Posture.Hold;
        var reason = targetId == 0 ? "you steer, nothing in reach" : moving ? "you steer, instant skills on the move" : "you steer, free to cast";
        BrainTelemetry.Record(snapshot, new MovePlan(MoveKind.Hold, snapshot.Self, snapshot.Self, 0f, Sprint: false, reason,
            Pursue: false, posture, targetId));

        if (settings.PicksTargets && targetId != 0)
        {
            MatchState.SetTarget(targetId);
        }
        rotation.Drive(snapshot, targetId, settings.PicksTargets, posture, snapshot.Self, manual.UnderBurst, holdStill);
    }

    private void KeepAutopilotReady(Vector3 self)
    {
        if (matchType.IsLargeScale())
        {
            TrackFrontlineBase(self);
            return;
        }

        var inSpawn = MatchState.HasStatus(PvpStatuses.SpawnProtection);
        if (inSpawn)
        {
            CaptureBasesAtSpawn(Svc.ClientState.TerritoryType);
        }
        matchFlow.LeftSpawn = !inSpawn;
        matchFlow.LeaveSpawnStartedAtMs = 0;
        matchFlow.LeaveSpawnNotBeforeMs = 0;
        matchFlow.AwaitingRespawnExit = false;
    }

    private void ScheduleRespawnExit()
    {
        if (!matchFlow.AwaitingRespawnExit)
        {
            return;
        }

        matchFlow.AwaitingRespawnExit = false;
        matchFlow.LeaveSpawnNotBeforeMs = Environment.TickCount64 + persona.NextReactionMs() * RespawnHesitationReactions;
    }

    private bool HesitatingInSpawn()
    {
        if (Environment.TickCount64 >= matchFlow.LeaveSpawnNotBeforeMs)
        {
            return false;
        }

        BrainTelemetry.RecordStatus(MatchState.Capture(), MoveKind.Hold, "taking a moment before leaving spawn", Posture.Idle);
        return true;
    }

    private void TickFrontlineLive()
    {
        rotation.TickDeathAndRespawn();
        if (IsDead())
        {
            matchFlow.FrontlineDeathSpot ??= MatchState.PlayerPosition();
            TeamBrain.OnDeath();
            movement.Stop();
            movement.OnDeath();
            matchFlow.MovementHeldUntilMs = 0;
            BrainTelemetry.RecordStatus(MatchState.Capture(), MoveKind.Retreat, "dead, waiting to respawn", Posture.Retreat);
            return;
        }

        TeamBrain.ObserveHp(MatchState.SelfHpFraction());
        signClearer.Tick();

        if (MatchState.LocalIsCasting())
        {
            rotation.TickCasting();
            if (!MatchState.LocalIsWalkCasting())
            {
                // The navmesh keeps following its current path while the mount is summoned on the move.
                var mounting = MatchState.LocalIsCastingMount();
                if (!mounting)
                {
                    movement.Stop();
                    matchFlow.MovementHeldUntilMs = 0;
                }
                BrainTelemetry.RecordStatus(MatchState.Capture(), MoveKind.Hold, mounting ? "wait: mounting on the move" : "wait: casting", Posture.Hold);
                return;
            }
        }

        var snapshot = MatchState.Capture();
        TrackFrontlineBase(snapshot.Self);
        var plan = TeamBrain.Decide(snapshot);
        BrainTelemetry.Record(snapshot, plan);
        movement.SetObstacles(snapshot.Structures);

        if (HandleMount(snapshot))
        {
            return;
        }
        // Idle forbids standing still (cast times, Elixir) behind a moving team; with an enemy near,
        // other postures are kept because escape dashes need them.
        var rotationPosture = TeamBrain.TeamOnTheMove
                              && (plan.Posture == Posture.Hold || snapshot.NearestEnemyDistance > MovingTeamEnemyNearYalms)
            ? Posture.Idle
            : plan.Posture;
        if (!Svc.Condition[ConditionFlag.Mounted]
            && HoldsStillForRotation(snapshot, plan.TargetId, rotationPosture, plan.Destination, TeamBrain.UnderBurst))
        {
            return;
        }

        ApplyBrainTarget(plan.TargetId);
        MoveAfterReaction(in plan);
    }

    private void TrackFrontlineBase(Vector3 self)
    {
        if (!matchFlow.FrontlineBaseChecked)
        {
            matchFlow.FrontlineBaseChecked = true;
            if (matchFlow.DutyBaselineTime == 0)
            {
                TeamBrain.MarkBase(self);
                LogDiagnostic($"Frontline: own base marked at the start position {self:F0}");
            }
        }

        if (matchFlow.FrontlineDeathSpot is not { } deathSpot)
        {
            return;
        }

        matchFlow.FrontlineDeathSpot = null;
        if (Vector3.Distance(self, deathSpot) > RespawnMinTravelYalms)
        {
            TeamBrain.MarkBase(self);
            LogDiagnostic($"Frontline: own base marked at the respawn position {self:F0}");
        }
    }

    private bool HandleMount(PvpSnapshot snapshot)
    {
        var inputs = new MountInputs(
            Mounted: Svc.Condition[ConditionFlag.Mounted],
            CanMount: !Svc.Condition[ConditionFlag.InCombat] && ActionOps.IsGeneralActionReady(GeneralActions.MountRoulette),
            NearestEnemyYalms: snapshot.NearestEnemyDistance,
            TravelYalms: TeamBrain.PlannedTravelYalms,
            CrowdRiding: TeamBrain.CrowdRiding);
        var decision = TeamBrain.DecideMount(in inputs, Environment.TickCount64);
        switch (decision.Intent)
        {
            case MountIntent.Mount:
                ActionOps.UseGeneralAction(GeneralActions.MountRoulette);
                break;
            case MountIntent.Dismount:
                ActionOps.UseGeneralAction(GeneralActions.Dismount);
                break;
            default:
                return false;
        }

        LogDiagnostic(decision.Reason);
        return true;
    }

    private void CaptureBasesAtSpawn(uint territory)
    {
        if (matchFlow.Bases is null && MatchState.PlayerPosition() is { } spawnPosition)
        {
            matchFlow.Bases = MatchState.IdentifyBases(territory, spawnPosition);
            if (matchFlow.Bases is { } bases)
                LogDiagnostic($"bases identified: own={bases.Own:F0} enemy={bases.Enemy:F0}");
        }
    }

    private Vector3? SpawnExit(uint territory, Vector3 self)
    {
        if (matchFlow.Bases is not { } bases)
        {
            return MatchState.NearestSafeAnchor(territory, self);
        }
        if (matchFlow.GateTarget is { } cached)
        {
            return cached;
        }
        if (SpreadAlongGate(bases) is not { } spread)
        {
            return bases.Own;
        }

        matchFlow.GateTarget = spread;
        return spread;
    }

    private Vector3? SpreadAlongGate(TeamBases bases)
    {
        if (persona.GateLateralYalms == 0f || VectorMath.FlatDirection(bases.Enemy - bases.Own) is not { } axis)
        {
            return bases.Own;
        }

        var nav = NavIpc.Instance;
        if (!nav.IsReady())
        {
            return null;
        }

        var candidate = bases.Own + VectorMath.RightOf(axis) * persona.GateLateralYalms;
        return nav.NearestPointReachable(candidate, GateSnapExtentXZ, GateSnapExtentY) is { } snapped
               && VectorMath.HorizontalDistance(snapped, candidate) <= GateSnapToleranceYalms
            ? snapped
            : bases.Own;
    }

    // Players are already pressed against the barrier when it drops. Requesting the gate path a few
    // seconds early hides pathfind latency, so the character is moving the moment the gate opens.
    private void ApproachGate(uint territory)
    {
        if (MatchState.PlayerPosition() is not { } self || SpawnExit(territory, self) is not { } exit)
        {
            return;
        }

        movement.IssueMove(exit, exit, SpawnExitArrivalRange);
        BrainTelemetry.RecordStatus(MatchState.Capture(), MoveKind.Engage, "gate opening soon, moving up", Posture.Reposition);
    }

    private bool TryLeaveSpawn(uint territory)
    {
        if (MatchState.PlayerPosition() is not { } self)
            return true;

        if (SpawnExit(territory, self) is not { } exit)
        {
            matchFlow.LeftSpawn = true;
            return true;
        }

        var now = Environment.TickCount64;
        var moveIssued = matchFlow.LeaveSpawnStartedAtMs != 0;
        if (!moveIssued)
        {
            matchFlow.LeaveSpawnStartedAtMs = now;
        }

        var flat = VectorMath.HorizontalDistance(self, exit);
        var arrived = flat <= SpawnExitArrivalRange;
        var pathEnded = moveIssued && !movement.IsPathing;
        var timedOut = now - matchFlow.LeaveSpawnStartedAtMs > SpawnExitTimeoutMs;
        if (arrived || pathEnded || timedOut)
        {
            matchFlow.LeftSpawn = true;
            LogDiagnostic(SpawnHandoffReason(arrived, pathEnded, flat));
            return true;
        }

        movement.IssueMove(exit, exit, SpawnExitArrivalRange);
        BrainTelemetry.RecordStatus(MatchState.Capture(), MoveKind.Engage, "leaving spawn, to gate anchor", Posture.Reposition);
        return false;
    }

    private static string SpawnHandoffReason(bool arrived, bool pathEnded, float flat)
    {
        if (arrived)
        {
            return $"off the spawn platform (anchor {flat:F1}y) -> brain takes over";
        }

        if (pathEnded)
        {
            return $"spawn exit path ended {flat:F1}y from anchor -> brain takes over";
        }

        return $"leave-spawn timeout ({SpawnExitTimeoutMs}ms, {flat:F1}y out) -> handing off to brain";
    }

    private void RunBrainTick(uint territory)
    {
        var snapshot = MatchState.Capture();

        if (!snapshot.HasObjective)
        {
            WarnMissingObjectiveOnce();
            if (HoldsStillForRotation(snapshot, 0, Posture.Reposition, snapshot.Self, brain.UnderBurst))
            {
                return;
            }
            AdvanceWithoutObjective(snapshot);
            return;
        }

        matchFlow.LoggedMissingObjective = false;

        var anchor = matchFlow.Bases?.Own ?? MatchState.NearestSafeAnchor(territory, snapshot.Self) ?? snapshot.Self;
        var plan = brain.Decide(snapshot, anchor, matchFlow.Bases?.Enemy, DetectOvertime());
        BrainTelemetry.Record(snapshot, plan);

        if (HoldsStillForRotation(snapshot, plan.TargetId, plan.Posture, plan.Destination, brain.UnderBurst))
        {
            return;
        }

        ApplyBrainTarget(plan.TargetId);
        MoveAfterReaction(in plan);
    }

    // A failed timer read also returns 0, so only a timer that ran and then stays at 0 counts as overtime.
    private bool DetectOvertime()
    {
        if (DutyOps.ContentTimeLeft() > 0)
        {
            matchFlow.SawLiveTimer = true;
            matchFlow.LiveTimerZeroSinceMs = 0;
            return false;
        }
        if (!matchFlow.SawLiveTimer)
        {
            return false;
        }

        var now = Environment.TickCount64;
        if (matchFlow.LiveTimerZeroSinceMs == 0)
        {
            matchFlow.LiveTimerZeroSinceMs = now;
        }
        if (now - matchFlow.LiveTimerZeroSinceMs < OvertimeZeroTimerMs)
        {
            return false;
        }

        if (!matchFlow.LoggedOvertime)
        {
            matchFlow.LoggedOvertime = true;
            LogDiagnostic("match timer ran out -> overtime");
        }
        return true;
    }

    // The reaction time delays only the change of path; targeting, defence and the rotation keep ticking.
    private void MoveAfterReaction(in MovePlan plan)
    {
        var now = Environment.TickCount64;
        // A pending hold is not restarted, or a flapping posture would keep the path from ever changing.
        if (movement.UpdatePosture(plan.Posture) && matchFlow.MovementHeldUntilMs == 0)
        {
            matchFlow.MovementHeldUntilMs = now + persona.NextReactionMs();
        }
        if (now >= matchFlow.MovementHeldUntilMs)
        {
            matchFlow.MovementHeldUntilMs = 0;
            movement.Execute(plan);
        }
    }

    // The crystal starts at the arena center, midway along the line joining the two bases. Standing
    // still until it resolves is what made the bot look parked at the spawn exit, so walk the line instead.
    private void AdvanceWithoutObjective(in PvpSnapshot snapshot)
    {
        if (matchFlow.Bases is not { } bases)
        {
            BrainTelemetry.Record(snapshot, new MovePlan(MoveKind.Hold, snapshot.Self, snapshot.Self, 0f, false, "no objective"));
            movement.HaltPathing();
            return;
        }

        var crystalLineCenter = Vector3.Lerp(bases.Own, bases.Enemy, 0.5f);
        BrainTelemetry.RecordStatus(snapshot, MoveKind.Engage, "no objective yet, advancing to crystal line", Posture.Reposition);
        movement.Execute(new MovePlan(MoveKind.Engage, crystalLineCenter, bases.Own, ObjectiveFallbackStopRange,
            Sprint: false, "advancing to crystal line"));
    }

    private void WarnMissingObjectiveOnce()
    {
        if (matchFlow.LoggedMissingObjective)
        {
            return;
        }

        matchFlow.LoggedMissingObjective = true;
        Warn($"objective not found among {Svc.Objects.Length} loaded objects (Tactical Crystal, BNpcName {TacticalCrystalNameId})");
    }

    private bool HoldsStillForRotation(PvpSnapshot snapshot, ulong targetId, Posture posture, Vector3 moveDestination, bool underBurst)
    {
        var outcome = rotation.Drive(snapshot, targetId, settings.BrainTargets, posture, moveDestination, underBurst, holdStill);
        if (outcome != RotationOutcome.Cast)
        {
            return false;
        }

        movement.Stop();
        matchFlow.MovementHeldUntilMs = 0;
        BrainTelemetry.RecordStatus(snapshot, MoveKind.Hold, "casting, holding still", Posture.Hold);
        return true;
    }

    private void ApplyBrainTarget(ulong targetId)
    {
        if (settings.BrainTargets && targetId != 0)
        {
            MatchState.SetTarget(targetId);
        }
    }

    private void LegacyCrystalMove()
    {
        var snapshot = MatchState.Capture();
        if (snapshot.Objective is not { } crystalPosition)
        {
            WarnMissingObjectiveOnce();
            BrainTelemetry.RecordStatus(snapshot, MoveKind.Hold, "no objective (legacy)");
            return;
        }

        var enemyOnPoint = false;
        for (var enemyIndex = 0; enemyIndex < snapshot.Enemies.Count; enemyIndex++)
        {
            var enemy = snapshot.Enemies[enemyIndex];
            if (Vector3.Distance(enemy.Position, crystalPosition) < CrystalEngageRadiusYalms)
            {
                enemyOnPoint = true;
                break;
            }
        }

        if (HazardAvoidance.TryDodge(snapshot, crystalPosition, out var exit, out var hazard, isReachable))
        {
            BrainTelemetry.RecordStatus(snapshot, MoveKind.Retreat, $"dodge {hazard.Source} (legacy)", Posture.Reposition);
            movement.Execute(new MovePlan(MoveKind.Retreat, exit, exit, LegacyCrystalStopRange, Sprint: true, "dodge (legacy)"));
            return;
        }

        var hold = Vector3.Distance(snapshot.Self, crystalPosition) < CrystalEngageRadiusYalms && enemyOnPoint;
        if (HoldsStillForRotation(snapshot, snapshot.CurrentTarget?.Id ?? 0, hold ? Posture.Hold : Posture.Push, crystalPosition, brain.UnderBurst))
        {
            return;
        }
        BrainTelemetry.RecordStatus(snapshot, hold ? MoveKind.Hold : MoveKind.Engage, hold ? "hold (legacy)" : "to crystal (legacy)");
        if (!hold)
            movement.Execute(new MovePlan(MoveKind.Engage, crystalPosition, crystalPosition, LegacyCrystalStopRange,
                Sprint: false, "to crystal (legacy)"));
        else
            movement.Stop();
    }
}
