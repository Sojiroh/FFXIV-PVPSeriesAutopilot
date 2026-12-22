using AutoPvpSeriesGrind.Core.Game;
using Dalamud.Game.ClientState.Objects.Types;
using ECommons.GameHelpers;

namespace AutoPvpSeriesGrind.Core.LimitBreak;

internal readonly record struct FiredLb(uint ActionId, uint TargetEntityId, string TargetName, int EnemiesAffected);

internal sealed class LbFirer(TargetSwapper swapper)
{
    private const long ConfirmTimeoutMs = 2000;

    private readonly TargetSwapper swapper = swapper;
    private readonly Dictionary<uint, PendingLb> pendingBySlot = [];

    private readonly record struct PendingLb(FiredLb Lb, long SubmittedAtMs);

    public long LastSubmitAtMs { get; private set; } = long.MinValue / 2;

    // Resubmitted on every ready tick, not throttled, so nothing else pressing buttons can overwrite the queued LB.
    // A used limit break turns into its follow-up on the same button (Deathflare, Encore of Light, Flare Star); pending
    // is kept per slot because the button has already changed by the time the sent action is seen to have gone off.
    public void Submit(uint jobId, IBattleChara target, int enemiesAffected)
    {
        var slotIds = LbCatalog.ResolveActionIds(jobId);
        var targetId = (ulong)target.EntityId;
        for (var slotIndex = 0; slotIndex < slotIds.Length; slotIndex++)
        {
            var slotId = slotIds[slotIndex];
            var actionId = ActionOps.Adjusted(slotId);
            if (LbCatalog.IsNeverPressed(actionId) || IsResolvedByEarlierSlot(slotIds, slotIndex, actionId)
                || !ActionOps.IsReady(actionId, targetId))
            {
                continue;
            }

            var profile = LbCatalog.ProfileFor(actionId);
            if (profile.CastSeconds > 0f && Player.IsMoving)
            {
                continue;
            }

            swapper.Swap(target);
            // Summon Bahamut and Mesotes want a placement: on the target for an offensive rule, on the player for a
            // defensive or utility one, which is what the decision hands over as the hard target in either case.
            var used = profile.TargetArea
                ? ActionOps.UseActionAt(actionId, targetId, target.Position)
                : ActionOps.UseAction(actionId, targetId);
            if (used)
            {
                LastSubmitAtMs = Environment.TickCount64;
                var lb = new FiredLb(actionId, target.EntityId, target.Name.TextValue, enemiesAffected);
                pendingBySlot[slotId] = new PendingLb(lb, LastSubmitAtMs);
            }
        }
    }

    // A sent limit break has gone off once its own recast runs; readiness also drops on a cast, stun or death. Call until false.
    public bool TryConfirm(out FiredLb fired)
    {
        var now = Environment.TickCount64;
        foreach (var (slotId, pending) in pendingBySlot)
        {
            if (now - pending.SubmittedAtMs > ConfirmTimeoutMs)
            {
                pendingBySlot.Remove(slotId);
                RunLog.Debug($"limit break: action {pending.Lb.ActionId} was never seen to go off");
                continue;
            }

            if (ActionOps.IsRecastActive(pending.Lb.ActionId))
            {
                pendingBySlot.Remove(slotId);
                fired = pending.Lb;
                return true;
            }
        }

        fired = default;
        return false;
    }

    // A limit break can resolve to a follow-up the catalog also lists on its own; it is sent once so it counts once.
    private static bool IsResolvedByEarlierSlot(uint[] slotIds, int slotIndex, uint actionId)
    {
        for (var earlierIndex = 0; earlierIndex < slotIndex; earlierIndex++)
        {
            if (ActionOps.Adjusted(slotIds[earlierIndex]) == actionId)
            {
                return true;
            }
        }

        return false;
    }
}
