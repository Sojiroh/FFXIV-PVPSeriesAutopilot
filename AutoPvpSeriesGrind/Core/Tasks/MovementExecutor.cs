using AutoPvpSeriesGrind.Core.Combat;
using AutoPvpSeriesGrind.Core.Game;
using AutoPvpSeriesGrind.Core.Humanize;
using AutoPvpSeriesGrind.Core.Ipc;
using AutoPvpSeriesGrind.Core.Rotation;
using AutoPvpSeriesGrind.Core.Util;
using Dalamud.Game.ClientState.Conditions;
using ECommons.DalamudServices;
using System.Numerics;
using System.Threading.Tasks;

namespace AutoPvpSeriesGrind.Core.Tasks;

internal sealed class MovementExecutor
{
    private const float SameDestinationDriftThreshold = 2.5f;
    private const float PursuitSameDestinationDriftThreshold = 1f;
    private const float HoldRepathSlack = 1.5f;

    private const int RepathCooldownMs = 2000;

    private const int DestinationCommitMs = 1800;
    private const float CommittedDriftThreshold = 6f;

    private const int StuckStrikesBeforeGivingUp = 3;
    private const float BackOffStopRange = 0.5f;
    private const float BackOffReachedYalms = 1f;
    private const int BackOffTimeoutMs = 5000;
    private const float BackOffSnapExtentXZ = 2f;
    private const float BackOffSnapExtentY = 3f;
    private const float MinBackOffYalms = 2f;

    private const int PathfindTimeoutMs = 5000;
    private const float MaxTravelYalmsPerSecond = 20f;
    private const float PassedWaypointSlackYalms = 3f;

    private const float PartialPathSlackYalms = 3f;
    private const float OffLevelSnapYalms = 3f;
    private const float ApproachArrivalYalms = 3f;
    private const float UnreachableSpotYalms = 4f;
    private const int UnreachableRememberMs = 30000;
    private const float FailedShortcutSpotYalms = 3f;
    private const int FailedShortcutRememberMs = 120000;
    private const float ViaJoinSlackYalms = 2f;

    private const float RouteSnapExtentYalms = 3f;
    private const float CornerSnapExtentXZ = 0.5f;
    private const float CornerSnapExtentY = 1.5f;

    private static NavIpc Nav => NavIpc.Instance;

    private static readonly Func<Vector3, Vector3, bool> Walkable = LedgeShortcut.IsWalkable;

    public bool IsPathing => Nav.IsFollowingPath() || HasLivePendingPath;

    private readonly StuckDetector stuck = new();
    private readonly SnagTracker snags = new();
    private readonly SpotMemory unreachable = new(UnreachableSpotYalms, UnreachableRememberMs);
    private readonly SpotMemory failedShortcuts = new(FailedShortcutSpotYalms, FailedShortcutRememberMs);
    private readonly RoutePlanner route = new();
    private readonly JumpScheduler jumps = new();
    private readonly Func<Vector3, Vector3?> snapRoute;
    private readonly Func<Vector3, Vector3?> snapCorner;
    private readonly Func<Vector3, bool> shortcutRejected;

    private Persona persona = Persona.Neutral;
    private IReadOnlyList<PvpStructure> obstacles = [];

    private Vector3? lastMoveDestination;
    private Vector3 followedEnd;
    private long lastMoveAtMs;
    private long destinationCommittedAtMs;
    private int backOffSide = 1;
    private Posture? lastPosture;
    private Vector3? backOff;
    private long backOffUntilMs;

    private Task<List<Vector3>>? pendingPath;
    private Task<List<Vector3>>? pendingTail;
    private NavigationRequest? pendingRequest;
    private Vector3? pendingVia;
    private Vector3 pendingRequested;
    private Vector3 pendingDestination;
    private Vector3 pendingTarget;
    private float pendingStopRange;
    private bool pendingPursue;
    private long pendingSinceMs;
    private bool pendingDiscarded;
    private long navmeshWaitStartedAtMs;
    private bool ownsMovement;

    public MovementExecutor()
    {
        snapRoute = static point => Nav.NearestPointReachable(point, RouteSnapExtentYalms, RouteSnapExtentYalms);
        snapCorner = static point => Nav.NearestPointReachable(point, CornerSnapExtentXZ, CornerSnapExtentY);
        shortcutRejected = point => failedShortcuts.Contains(point, Environment.TickCount64);
    }

    private bool HasLivePendingPath => pendingPath is not null && !pendingDiscarded;

    public void SetPersona(in Persona value) => persona = value;

    public void SetObstacles(IReadOnlyList<PvpStructure> structures) => obstacles = structures;

    public bool IsReachable(Vector3 point) => !unreachable.Contains(point, Environment.TickCount64);

    public void Reset()
    {
        Stop();
        ClearPending();
        stuck.Reset();
        snags.Reset();
        unreachable.Clear();
        failedShortcuts.Clear();
        route.Reset();
        jumps.Reset();
        obstacles = [];
        lastMoveDestination = null;
        lastMoveAtMs = 0;
        destinationCommittedAtMs = 0;
        lastPosture = null;
        pendingPath = null;
        pendingTail = null;
        pendingDiscarded = false;
        navmeshWaitStartedAtMs = 0;
    }

    // A respawned player starts elsewhere, so old snags must not steer it away from the objective.
    public void OnDeath()
    {
        unreachable.Clear();
        snags.Reset();
    }

    public bool UpdatePosture(Posture posture)
    {
        var changed = lastPosture != posture;
        lastPosture = posture;
        if (changed)
        {
            destinationCommittedAtMs = 0;
        }
        return changed;
    }

    public static void EnsureSprinting()
    {
        if (Svc.Condition[ConditionFlag.Mounted] || MatchState.HasStatus(PvpStatuses.Sprint) || MatchState.HasStatus(PvpStatuses.Guard))
        {
            return;
        }

        ActionOps.UseAction(PvpActions.Sprint);
    }

    public void HaltPathing()
    {
        DiscardPendingPath();
        jumps.ClearShortcut();
        if (ownsMovement)
        {
            Nav.Stop();
            ownsMovement = false;
        }
    }

    public void Stop()
    {
        backOff = null;
        jumps.ClearShortcut();
        var discarded = DiscardPendingPath();
        if (!discarded && !ownsMovement)
        {
            return;
        }

        if (ownsMovement) Nav.Stop();
        ownsMovement = false;
        lastMoveDestination = null;
        destinationCommittedAtMs = 0;
    }

    public void Execute(in MovePlan plan)
    {
        if (TryContinueBackOff(plan))
        {
            return;
        }

        if (HasLivePendingPath && Vector3.Distance(pendingRequested, plan.Destination) > 12f)
        {
            DiscardPendingPath();
            lastMoveAtMs = 0;
        }
        Pump();
        if (plan.Sprint)
        {
            EnsureSprinting();
        }

        if (TryRecoverFromStuck(plan))
        {
            return;
        }

        switch (plan.Kind)
        {
            case MoveKind.Hold:
                HoldAt(plan.Destination, plan.Fallback, plan.StopRange);
                break;

            case MoveKind.Engage:
            case MoveKind.Retreat:
                MoveTowards(plan.Destination, plan.Fallback, plan.StopRange, plan.Pursue,
                    allowDetour: plan.Kind != MoveKind.Retreat);
                break;
        }
    }

    public void IssueMove(Vector3 destination, Vector3 fallback, float stopRange, bool pursue = false)
    {
        Pump();
        MoveTowards(destination, fallback, stopRange, pursue);
    }

    private void MoveTowards(Vector3 destination, Vector3 fallback, float stopRange, bool pursue, bool allowDetour = true)
    {
        if (!VectorMath.IsFinite(destination) || !VectorMath.IsFinite(fallback) || !float.IsFinite(stopRange))
        {
            Stop();
            return;
        }
        if (!NavmeshReady())
        {
            return;
        }

        var now = Environment.TickCount64;
        var requested = destination;
        if (unreachable.TryRecall(destination, now, out var approach))
        {
            if (DistanceToSelf(approach) <= stopRange + ApproachArrivalYalms)
            {
                return;
            }
            destination = approach;
            fallback = approach;
        }

        var driftThreshold = DriftThreshold(pursue);
        var stopSlack = pursue ? 0f : SameDestinationDriftThreshold;
        if (ShouldSkipRepath(destination, stopRange, driftThreshold, stopSlack))
        {
            return;
        }
        if (pendingPath is not null || MatchState.PlayerPosition() is not { } self)
        {
            return;
        }

        var target = ResolveTarget(destination, fallback, rememberOffLevel: !pursue, now);
        if (!RequestRoute(self, target, allowDetour, now))
        {
            return;
        }

        pendingRequested = requested;
        pendingDestination = destination;
        pendingTarget = target;
        pendingStopRange = stopRange;
        pendingPursue = pursue;
        pendingSinceMs = now;
        pendingDiscarded = false;

        lastMoveDestination = destination;
        lastMoveAtMs = now;
        destinationCommittedAtMs = now;
    }

    private Vector3 ResolveTarget(Vector3 destination, Vector3 fallback, bool rememberOffLevel, long now)
    {
        if (Nav.NearestPointReachable(destination) is not { } snapped)
        {
            return (fallback != destination ? Nav.NearestPointReachable(fallback) : null) ?? fallback;
        }

        if (rememberOffLevel && MathF.Abs(snapped.Y - destination.Y) > OffLevelSnapYalms)
        {
            unreachable.Remember(destination, snapped, now);
            RunLog.Debug($"{destination:F0} sits on a level the mesh cannot reach -> heading for {snapped:F0} instead");
        }
        return snapped;
    }

    private bool RequestRoute(Vector3 self, Vector3 target, bool allowDetour, long now)
    {
        ClearPending();
        pendingRequest = new NavigationRequest();
        Vector3? via = null;
        if (!allowDetour)
        {
            route.Abandon();
        }
        else
        {
            via = route.Via(self, target, in persona, snapRoute, out var newTrip);
            if (newTrip)
            {
                jumps.PlanHop(VectorMath.HorizontalDistance(self, target), persona.HopChance, now);
            }
        }

        if (via is { } viaPoint)
        {
            pendingPath = pendingRequest.Track(Nav.Pathfind(self, viaPoint, pendingRequest.Token));
            pendingTail = pendingRequest.Track(Nav.Pathfind(viaPoint, target, pendingRequest.Token));
            if (pendingPath is not null && pendingTail is not null)
            {
                pendingVia = viaPoint;
                return true;
            }
            ClearPending();
            pendingRequest = new NavigationRequest();
        }

        if (via is not null)
        {
            route.Abandon();
        }
        if (pendingRequest.Track(Nav.Pathfind(self, target, pendingRequest.Token)) is not { } direct)
        {
            ClearPending();
            return false;
        }

        pendingPath = direct;
        pendingTail = null;
        pendingVia = null;
        return true;
    }

    private void HoldAt(Vector3 destination, Vector3 fallback, float stopRange)
    {
        var holdRadius = stopRange + HoldRepathSlack;
        if (DistanceToSelf(destination) > holdRadius)
        {
            MoveTowards(destination, fallback, stopRange, pursue: false);
            return;
        }
        if (lastMoveDestination is { } last && Vector3.Distance(last, destination) > holdRadius)
        {
            Stop();
        }
    }

    private void Pump()
    {
        ApplyFinishedPath();
        if (MatchState.PlayerPosition() is not { } self)
        {
            return;
        }

        var now = Environment.TickCount64;
        var remaining = lastMoveDestination is { } destination ? VectorMath.HorizontalDistance(self, destination) : 0f;
        jumps.Tick(self, Nav.IsFollowingPath(), remaining, now);
        if (!jumps.ShortcutStalled)
        {
            return;
        }
        if (IsHeldInPlace())
        {
            jumps.ForgiveStall(now);
            return;
        }
        AbandonShortcut(self, now);
    }

    private static bool IsHeldInPlace()
        => MatchState.HasStatus(PvpStatuses.Stun) || MatchState.HasStatus(PvpStatuses.Bind) || MatchState.HasStatus(PvpStatuses.DeepFreeze);

    private void AbandonShortcut(Vector3 self, long now)
    {
        failedShortcuts.Remember(self, self, now);
        RunLog.Debug($"ledge shortcut to {jumps.ShortcutEnd:F0} is blocked -> back to the mesh route");
        Stop();
        lastMoveAtMs = 0;
    }

    private void ApplyFinishedPath()
    {
        if (pendingPath is not { } head)
        {
            return;
        }

        var ageMs = Environment.TickCount64 - pendingSinceMs;
        if (!head.IsCompleted || pendingTail is { IsCompleted: false })
        {
            if (ageMs > PathfindTimeoutMs)
            {
                RunLog.Debug($"pathfind to {pendingDestination:F0} still running after {ageMs}ms, giving up on it");
                HaltPathing();
            }
            return;
        }

        var tail = pendingTail;
        var discarded = pendingDiscarded;
        ClearPending();
        if (discarded || !Nav.IsReady())
        {
            return;
        }
        if (!head.IsCompletedSuccessfully || tail is { IsCompletedSuccessfully: false })
        {
            RunLog.Debug($"pathfind to {pendingDestination:F0} failed: {(head.Exception ?? tail?.Exception)?.GetBaseException().Message}");
            HaltPathing();
            return;
        }
        if (MatchState.PlayerPosition() is not { } self || Assemble(self, head.Result, tail?.Result) is not { } waypoints)
        {
            HaltPathing();
            return;
        }

        // A partial path already stops short of the destination; trimming it would stop another stop range short.
        if (!Shape(waypoints))
        {
            PathTrim.ShortenTail(waypoints, pendingStopRange);
        }
        PathTrim.DropPassed(waypoints, self, ageMs / 1000f * MaxTravelYalmsPerSecond + PassedWaypointSlackYalms);
        if (waypoints.Count == 0)
        {
            HaltPathing();
            return;
        }

        jumps.ClearShortcut();
        if (persona.JumpsLedges && !Svc.Condition[ConditionFlag.Mounted])
        {
            jumps.TryShortcut(self, waypoints, obstacles, shortcutRejected, Environment.TickCount64);
        }
        followedEnd = waypoints[^1];
        Nav.FollowWaypoints(waypoints);
        ownsMovement = true;
    }

    private List<Vector3>? Assemble(Vector3 self, List<Vector3> head, List<Vector3>? tail)
    {
        if (head.Count == 0 || head.Any(point => !VectorMath.IsFinite(point))
            || (tail is not null && tail.Any(point => !VectorMath.IsFinite(point))))
        {
            return null;
        }
        if (tail is null || pendingVia is not { } via)
        {
            return head;
        }

        // The last point is the requested one whether the mesh reaches it or not; the one before is where the mesh ends.
        if (Vector3.Distance(head[Math.Max(head.Count - 2, 0)], via) > ViaJoinSlackYalms || tail.Count == 0)
        {
            RunLog.Debug($"detour point {via:F0} is out of reach -> taking the direct route");
            route.Abandon();
            lastMoveAtMs = 0;
            return null;
        }

        head.AddRange(tail);
        if (RoutePlanner.IsDetourTooLong(self, pendingTarget, VectorMath.PathLength(self, head, head.Count - 1)))
        {
            RunLog.Debug($"detour through {via:F0} runs too long -> taking the direct route");
            route.Abandon();
            lastMoveAtMs = 0;
            return null;
        }
        return head;
    }

    private bool Shape(List<Vector3> waypoints)
    {
        var partial = PathTrim.TryDropOffMeshTail(waypoints, PartialPathSlackYalms);
        if (partial)
        {
            var end = waypoints[^1];
            if (!pendingPursue)
            {
                unreachable.Remember(pendingRequested, end, Environment.TickCount64);
                // The next tick recalls the mesh end; it must match, or a re-path trims a stop range off it.
                lastMoveDestination = end;
            }
            RunLog.Debug($"no full path to {pendingDestination:F0} (ends {Vector3.Distance(end, pendingTarget):F1}y short) -> going as close as the mesh allows");
        }

        RouteShaper.SkirtStructures(waypoints, obstacles, snapRoute, Walkable);
        RouteShaper.RoundCorners(waypoints, persona.CornerRounding, snapCorner, Walkable);
        return partial;
    }

    private void ClearPending()
    {
        pendingPath = null;
        pendingTail = null;
        pendingRequest?.Dispose();
        pendingRequest = null;
    }

    private bool DiscardPendingPath()
    {
        if (!HasLivePendingPath)
        {
            return false;
        }

        pendingDiscarded = true;
        ClearPending();
        return true;
    }

    private bool NavmeshReady()
    {
        if (Nav.IsReady())
        {
            if (navmeshWaitStartedAtMs != 0)
            {
                RunLog.Info($"navmesh ready after {(Environment.TickCount64 - navmeshWaitStartedAtMs) / 1000f:F1}s -> moving");
                navmeshWaitStartedAtMs = 0;
            }
            return true;
        }

        if (navmeshWaitStartedAtMs == 0)
        {
            navmeshWaitStartedAtMs = Environment.TickCount64;
            RunLog.Info($"navmesh still loading (progress {Nav.BuildProgress():F2}) -> holding movement until it is ready");
        }
        Stop();
        return false;
    }

    private bool TryRecoverFromStuck(in MovePlan plan)
    {
        if (MatchState.PlayerPosition() is not { } self)
        {
            return false;
        }
        // A dash or knockback can leave the old path far behind while the player is still where the plan wants it.
        var cutShort = PathCutShort(self)
                       && Vector3.Distance(self, plan.Destination) > plan.StopRange + SameDestinationDriftThreshold;
        if (!stuck.IsStuck(self, Nav.IsFollowingPath() || cutShort))
        {
            return false;
        }

        var now = Environment.TickCount64;
        stuck.Reset();
        if (IsHeldInPlace())
        {
            return false;
        }
        if (jumps.ShortcutActive)
        {
            AbandonShortcut(self, now);
            return true;
        }

        var strikes = snags.Strike(self, now);
        if (strikes == 1 && JumpOps.TryJump())
        {
            RunLog.Debug("stuck on a snag -> jumping it");
            return true;
        }

        var point = PickBackOff(self, plan.Destination, strikes);
        if (strikes >= StuckStrikesBeforeGivingUp)
        {
            unreachable.Remember(plan.Destination, point ?? self, now);
            RunLog.Debug($"stuck {strikes} times at {self:F0} heading for {plan.Destination:F0} -> leaving it alone for a while");
        }

        Stop();
        lastMoveAtMs = 0;
        if (point is not { } backOffPoint)
        {
            return true;
        }

        RunLog.Debug($"stuck {strikes}x at {self:F0} -> backing off to {backOffPoint:F0} before re-pathing");
        backOff = backOffPoint;
        backOffUntilMs = now + BackOffTimeoutMs;
        MoveTowards(backOffPoint, backOffPoint, BackOffStopRange, pursue: false);
        return true;
    }

    // vnavmesh can stop a stuck path itself, which must not hide the snag from us.
    private bool PathCutShort(Vector3 self)
        => ownsMovement
           && VectorMath.HorizontalDistance(self, followedEnd) > ApproachArrivalYalms
           && lastMoveDestination is { } destination
           && Vector3.Distance(self, destination) > pendingStopRange + SameDestinationDriftThreshold;

    // A fresh path from the same spot runs into the same snag, so step away from it before following the plan again.
    private bool TryContinueBackOff(in MovePlan plan)
    {
        if (backOff is not { } point)
        {
            return false;
        }
        if (Environment.TickCount64 >= backOffUntilMs || DistanceToSelf(point) <= BackOffReachedYalms)
        {
            backOff = null;
            lastMoveAtMs = 0;
            return false;
        }

        Pump();
        if (!TryRecoverFromStuck(plan))
        {
            MoveTowards(point, point, BackOffStopRange, pursue: false);
        }
        return true;
    }

    private Vector3? PickBackOff(Vector3 self, Vector3 destination, int strikes)
    {
        if ((MatchState.PlayerFacing() ?? VectorMath.FlatDirection(destination - self)) is not { } facing)
        {
            return null;
        }

        for (var sideIndex = 0; sideIndex < 2; sideIndex++)
        {
            backOffSide = -backOffSide;
            var candidate = SnagTracker.BackOffPoint(self, facing, strikes, backOffSide);
            if (Nav.NearestPointReachable(candidate, BackOffSnapExtentXZ, BackOffSnapExtentY) is { } snapped
                && VectorMath.HorizontalDistance(snapped, self) >= MinBackOffYalms)
            {
                return snapped;
            }
        }
        return null;
    }

    private float DriftThreshold(bool pursue)
    {
        if (pursue)
        {
            return PursuitSameDestinationDriftThreshold;
        }
        return WithinCommitWindow() ? CommittedDriftThreshold : SameDestinationDriftThreshold;
    }

    private bool WithinCommitWindow()
        => destinationCommittedAtMs != 0 && Environment.TickCount64 - destinationCommittedAtMs < DestinationCommitMs;

    private bool ShouldSkipRepath(Vector3 destination, float stopRange, float driftThreshold, float stopSlack)
    {
        if (lastMoveDestination is not { } last || Vector3.Distance(destination, last) >= driftThreshold)
        {
            return false;
        }

        if (IsPathing)
        {
            return true;
        }

        if (DistanceToSelf(destination) <= stopRange + stopSlack)
        {
            return true;
        }

        return Environment.TickCount64 - lastMoveAtMs < RepathCooldownMs;
    }

    private static float DistanceToSelf(Vector3 point)
        => MatchState.PlayerPosition() is { } self ? Vector3.Distance(self, point) : float.MaxValue;
}
