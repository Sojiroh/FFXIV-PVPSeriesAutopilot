namespace AutoPvpSeriesGrind.Core.Combat;

public sealed class CustomFrontlineProfile
{
    internal const float RetreatMarginYalms = 2f;
    private const float RecoveryMarginHp = 0.05f;

    public int FrontOffset { get; set; } = ModerateFrontlineBaseline.FrontOffset;
    public int BackOffset { get; set; } = ModerateFrontlineBaseline.BackOffset;
    public int RetreatOffset { get; set; } = ModerateFrontlineBaseline.RetreatOffset;
    public int RegroupDistance { get; set; } = ModerateFrontlineBaseline.RegroupDistance;
    public int MountDistance { get; set; } = ModerateFrontlineBaseline.MountDistance;
    public int EnemyAwareRadius { get; set; } = ModerateFrontlineBaseline.EnemyAwareRadius;
    public int EngageRange { get; set; } = ModerateFrontlineBaseline.EngageRange;
    public int HurtHpPercent { get; set; } = ModerateFrontlineBaseline.HurtHpPercent;
    public int FocusedHurtHpPercent { get; set; } = ModerateFrontlineBaseline.FocusedHurtHpPercent;
    public int RecoveredHpPercent { get; set; } = ModerateFrontlineBaseline.RecoveredHpPercent;
    public int FocusHurtCount { get; set; } = ModerateFrontlineBaseline.FocusHurtCount;
    public int BurstSensitivityPercent { get; set; } = ModerateFrontlineBaseline.BurstSensitivityPercent;

    internal FrontlineProfile ToProfile()
    {
        // The sliders are independent: a retreat spot past the regroup line, or "recovered" below "hurt",
        // flips the plan back and forth every tick.
        var regroupDistance = Math.Max(5, RegroupDistance);
        var hurtHp = MathF.Min(Pct(HurtHpPercent), 1f - RecoveryMarginHp);
        return new(
            FrontOffset: NonNeg(FrontOffset),
            BackOffset: NonNeg(BackOffset),
            RetreatOffset: MathF.Min(NonNeg(RetreatOffset), regroupDistance - RetreatMarginYalms),
            RegroupDistance: regroupDistance,
            MountDistance: Math.Max(10, MountDistance),
            EnemyAwareRadius: NonNeg(EnemyAwareRadius),
            EngageRange: Math.Max(5, EngageRange),
            HurtHp: hurtHp,
            FocusedHurtHp: Pct(FocusedHurtHpPercent),
            RecoveredHp: MathF.Max(Pct(RecoveredHpPercent), MathF.Min(1f, hurtHp + RecoveryMarginHp)),
            FocusHurtCount: Math.Max(1, FocusHurtCount),
            BurstDropPerSec: Math.Clamp(BurstSensitivityPercent, 5, 100) / 100f);
    }

    private static float Pct(int percent) => Math.Clamp(percent, 0, 100) / 100f;
    private static float NonNeg(int yalms) => Math.Max(0, yalms);
}
