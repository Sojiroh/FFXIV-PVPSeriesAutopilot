using ECommons.DalamudServices;
using Dalamud.Plugin.Ipc;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using static AutoPvpSeriesGrind.Core.ApsgConstants;
using MeshStatus = (uint TerritoryId, bool GroundReady, bool FlightReady, bool JumpsReady, bool IsBuilding, float Progress);

namespace AutoPvpSeriesGrind.Core.Ipc;

// MappingTheRealm runs one route at a time for every plugin. A route is a Task that ends on arrival, on Stop or on failure,
// and Stop only ends the routes this plugin started.
internal sealed class NavIpc
{
    private const float DefaultHalfExtentXZ = 5f;
    private const float DefaultHalfExtentY = 5f;
    private const float BuildIdle = -1f;
    private const string RouteFailureCodeKey = "MappingTheRealm.Code";
    private const string NoRouteCode = "NoRoute";

    // The part of MappingTheRealm's MovementOptions used here; Dalamud converts it by shape.
    private sealed record RouteOptions(bool UseJumps);

    private static readonly RouteOptions WithJumps = new(UseJumps: true);

    private static NavIpc? instance;
    public static NavIpc Instance => instance ??= new NavIpc();

    private readonly ICallGateSubscriber<MeshStatus> getMeshStatus;
    private readonly ICallGateSubscriber<bool> isMoving;
    private readonly ICallGateSubscriber<bool> isPathing;
    private readonly ICallGateSubscriber<Vector3, float, float, Vector3?> getNearestPointOnMesh;
    private readonly ICallGateSubscriber<Vector3, Vector3, float, CancellationToken, Task<Vector3[]>> calculateWalkingPath;
    private readonly ICallGateSubscriber<Vector3[], bool, Task> moveAlongPath;
    private readonly ICallGateSubscriber<Vector3, bool, RouteOptions?, Task> moveTo;
    private readonly ICallGateSubscriber<object> stop;

    private readonly Func<MeshStatus> meshStatusCall;
    private readonly Func<bool> isMovingCall;
    private readonly Func<bool> isPathingCall;
    private readonly Action stopCall;

    private Task route = Task.CompletedTask;
    private int routeSerial;
    private volatile bool foundNoRoute;

    private NavIpc()
    {
        getMeshStatus = Svc.PluginInterface.GetIpcSubscriber<MeshStatus>(IpcGates.NavGetMeshStatus);
        isMoving = Svc.PluginInterface.GetIpcSubscriber<bool>(IpcGates.NavIsMoving);
        isPathing = Svc.PluginInterface.GetIpcSubscriber<bool>(IpcGates.NavIsPathing);
        getNearestPointOnMesh = Svc.PluginInterface.GetIpcSubscriber<Vector3, float, float, Vector3?>(IpcGates.NavNearestPointOnMesh);
        calculateWalkingPath = Svc.PluginInterface.GetIpcSubscriber<Vector3, Vector3, float, CancellationToken, Task<Vector3[]>>(IpcGates.NavCalculateWalkingPath);
        moveAlongPath = Svc.PluginInterface.GetIpcSubscriber<Vector3[], bool, Task>(IpcGates.NavMoveAlongPath);
        moveTo = Svc.PluginInterface.GetIpcSubscriber<Vector3, bool, RouteOptions?, Task>(IpcGates.NavMoveTo);
        stop = Svc.PluginInterface.GetIpcSubscriber<object>(IpcGates.NavStop);
        meshStatusCall = getMeshStatus.InvokeFunc;
        isMovingCall = isMoving.InvokeFunc;
        isPathingCall = isPathing.InvokeFunc;
        stopCall = stop.InvokeAction;
    }

    public bool IsAvailable => calculateWalkingPath.HasFunction && moveAlongPath.HasFunction;

    // A ground path that needs no jump or drop. Null when the query could not be started, empty when walking does not get there.
    public Task<Vector3[]>? WalkingPath(Vector3 from, Vector3 to, CancellationToken cancellationToken)
    {
        var path = IpcGate.Invoke<Task<Vector3[]>?>(calculateWalkingPath.HasFunction,
            () => calculateWalkingPath.InvokeFunc(from, to, 0f, cancellationToken), null, "CalculateWalkingPath failed");
        path?.ContinueWith(static task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return path;
    }

    // Follows the waypoints as given, without pathfinding. False when the route could not be requested.
    public bool MoveAlong(Vector3[] waypoints)
        => StartRoute(moveAlongPath.HasFunction, () => moveAlongPath.InvokeFunc(waypoints, false));

    // MappingTheRealm plans and follows the route itself, jumping and dropping off ledges where walking does not get there.
    public bool MoveTo(Vector3 destination)
        => StartRoute(moveTo.HasFunction, () => moveTo.InvokeFunc(destination, false, WithJumps));

    // True when the last route ended because MappingTheRealm found no way to its destination.
    public bool FoundNoRoute => foundNoRoute;

    public void Stop()
    {
        Interlocked.Increment(ref routeSerial);
        IpcGate.Run(stop.HasAction, stopCall, "Stop failed");
    }

    // True while our route is queued or running, and while anything else is walking the character.
    public bool IsFollowingPath() => !route.IsCompleted || IsMoving();

    public bool IsReady() => IsReady(Status());

    // The ground mesh can still be building after the zone is usable; movement already works then.
    public float BuildProgress()
    {
        var status = Status();
        return status.IsBuilding && !IsReady(status) ? Math.Clamp(status.Progress, 0f, 1f) : BuildIdle;
    }

    public Vector3? NearestPoint(Vector3 point, float halfExtentXZ = DefaultHalfExtentXZ, float halfExtentY = DefaultHalfExtentY)
        => IpcGate.Invoke(getNearestPointOnMesh.HasFunction,
            () => getNearestPointOnMesh.InvokeFunc(point, halfExtentXZ, halfExtentY), (Vector3?)null,
            "GetNearestPointOnMesh failed");

    private bool IsMoving() => IpcGate.Invoke(isMoving.HasFunction, isMovingCall, false, "IsMoving failed");

    private MeshStatus Status() => IpcGate.Invoke(getMeshStatus.HasFunction, meshStatusCall, default, "GetMeshStatus failed");

    // The status is always for the zone the player is in.
    private static bool IsReady(MeshStatus status) => status.GroundReady || status.FlightReady;

    private bool StartRoute(bool hasFunction, Func<Task> request)
    {
        if (!hasFunction)
        {
            return false;
        }

        var previous = route;
        var replacing = !previous.IsCompleted;
        // MappingTheRealm refuses a route while another plugin's route or walk is active, and files a failure report for it.
        if (!replacing && (IsMoving() || IpcGate.Invoke(isPathing.HasFunction, isPathingCall, false, "IsPathing failed")))
        {
            return false;
        }

        var serial = Interlocked.Increment(ref routeSerial);
        if (replacing)
        {
            IpcGate.Run(stop.HasAction, stopCall, "Stop failed");
        }
        foundNoRoute = false;
        route = RunRoute(previous, serial, request);
        return true;
    }

    // A stopped route still holds MappingTheRealm's queue until it has wound down, so the next one waits for it.
    private async Task RunRoute(Task previous, int serial, Func<Task> request)
    {
        await previous.ConfigureAwait(false);
        try
        {
            Task? started = null;
            await Svc.Framework.RunOnFrameworkThread(() =>
            {
                if (serial == Volatile.Read(ref routeSerial))
                {
                    started = request();
                }
            }).ConfigureAwait(false);
            if (started is not null)
            {
                await started.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            foundNoRoute = serial == Volatile.Read(ref routeSerial) && exception.Data[RouteFailureCodeKey] as string == NoRouteCode;
            RunLog.Info($"MappingTheRealm ended the route early: {exception.GetBaseException().Message}");
        }
    }
}
