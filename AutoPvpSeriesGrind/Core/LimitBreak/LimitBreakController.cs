using AutoPvpSeriesGrind.Core.Game;
using AutoPvpSeriesGrind.Core.Rotation;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using ECommons.DalamudServices;

namespace AutoPvpSeriesGrind.Core.LimitBreak;

// Fires the PvP limit break in any PvP duty, whether or not a grind run is active, the way the standalone
// Auto PVP LB plugin did before it was folded in here.
internal sealed class LimitBreakController : IDisposable
{
    public const string LegacyPluginInternalName = "PvpAutoLb";

    private const long TickIntervalMs = 33;
    private const long FiringHoldMs = 300;
    private const string DisablePluginCommand = "/xldisableplugin";

    private readonly TargetSwapper swapper = new();
    private readonly LbFirer firer;
    private readonly HpTracker hpTracker = new();
    private readonly FireDecisionMaker decisionMaker = new();
    private readonly List<IBattleChara> hostiles = new(16);
    private readonly List<IBattleChara> allies = new(8);
    private long nextTickAtMs;

    public bool LegacyPluginLoaded { get; private set; }

    // The rotation steps aside while this is true, so its next button press cannot replace the queued limit break.
    public bool Firing => Environment.TickCount64 - firer.LastSubmitAtMs < FiringHoldMs;

    public LimitBreakController()
    {
        firer = new LbFirer(swapper);
        RefreshLegacyPlugin();
        Svc.PluginInterface.ActivePluginsChanged += OnActivePluginsChanged;
        Svc.Framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        Svc.Framework.Update -= OnUpdate;
        Svc.PluginInterface.ActivePluginsChanged -= OnActivePluginsChanged;
    }

    public void DisableLegacyPlugin()
    {
        if (!Svc.Commands.ProcessCommand($"{DisablePluginCommand} \"{LegacyPluginInternalName}\""))
        {
            RunLog.Warning($"{DisablePluginCommand} was not accepted; disable Auto PVP LB in /xlplugins.");
        }
    }

    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs arguments) => RefreshLegacyPlugin();

    private void RefreshLegacyPlugin()
    {
        var loaded = false;
        foreach (var installedPlugin in Svc.PluginInterface.InstalledPlugins)
        {
            if (installedPlugin.IsLoaded && installedPlugin.InternalName == LegacyPluginInternalName)
            {
                loaded = true;
                break;
            }
        }

        if (loaded == LegacyPluginLoaded)
        {
            return;
        }

        LegacyPluginLoaded = loaded;
        RunLog.Info(loaded
            ? "limit break: the old Auto PVP LB plugin is loaded, so the built-in limit break stays off until it is disabled"
            : "limit break: the old Auto PVP LB plugin is gone, the built-in limit break takes over");
    }

    private void OnUpdate(IFramework framework)
    {
        try
        {
            Tick();
        }
        catch (Exception exception)
        {
            RunLog.Error(exception, "limit break tick failed");
        }
    }

    private void Tick()
    {
        swapper.TryRestore();

        var now = Environment.TickCount64;
        if (now < nextTickAtMs)
        {
            return;
        }

        nextTickAtMs = now + TickIntervalMs;
        var settings = Plugin.Cfg.LimitBreak;
        if (!settings.Enabled || LegacyPluginLoaded || !Svc.ClientState.IsPvP || Svc.Objects.LocalPlayer is not { } self
            || !LbDuty.IsAllowed(settings.EnabledDuties))
        {
            return;
        }

        // Confirmed before the next decision, so the report carries the target the limit break was sent at.
        while (firer.TryConfirm(out var fired))
        {
            Report(in fired, settings);
        }

        var jobId = self.ClassJob.RowId;
        var profile = LbCatalog.ResolveProfile(jobId);
        if (profile.ActionId == 0)
        {
            return;
        }

        var rule = settings.RuleFor(jobId);
        Scan(self, rule, profile.Range, now);
        // Any action ends Guard, limit breaks included.
        if (MatchState.HasStatus(self, PvpStatuses.Guard))
        {
            return;
        }

        if (decisionMaker.Decide(in profile, rule, settings, self, hostiles, allies, hpTracker) is { } decision)
        {
            firer.Submit(jobId, decision.HardTarget, decision.EnemiesAffected);
        }
    }

    private void Scan(IPlayerCharacter self, LbRule rule, float actionRangeYalms, long nowMs)
    {
        var scanRange = rule.Mode == LbFireMode.Offensive
            ? FireDecisionMaker.ScanRangeYalms
            : MathF.Max(FireDecisionMaker.ScanRangeYalms, MathF.Max(rule.EnemyRadiusYalms, rule.AllyRadiusYalms));
        TargetSelector.ScanHostiles(self, MathF.Max(scanRange, actionRangeYalms), hostiles);
        for (var hostileIndex = 0; hostileIndex < hostiles.Count; hostileIndex++)
        {
            var hostile = hostiles[hostileIndex];
            hpTracker.Sample(hostile.EntityId, hostile.CurrentHp, nowMs);
        }

        if (rule.Mode == LbFireMode.Offensive)
        {
            allies.Clear();
            return;
        }

        TargetSelector.ScanAllies(self, scanRange, allies);
    }

    private static void Report(in FiredLb fired, LimitBreakOptions settings)
    {
        var actionName = LbCatalog.ActionName(fired.ActionId);
        RunLog.Info($"limit break: fired {actionName} ({fired.ActionId}) on 0x{fired.TargetEntityId:X} (caught {fired.EnemiesAffected})");
        LbFeedback.OnFire(settings, actionName, fired.TargetName);
    }
}
