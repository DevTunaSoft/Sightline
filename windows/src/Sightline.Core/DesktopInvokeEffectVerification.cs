namespace Sightline.Core;

/// <summary>
/// One side's observable state for a single desktop target, captured before
/// or after an Invoke. Every field is nullable: <see langword="null"/> means
/// the pattern was absent or unreadable on that side, so the field cannot
/// count as evidence of an effect when either side is null. State strings
/// are enum names (for example toggle or expand/collapse values) supplied by
/// the caller; only their presence and equality are consulted here, and no
/// state value is ever copied into an assessment.
/// </summary>
public sealed record DesktopTargetState(
    bool? IsEnabled = null,
    string? ToggleState = null,
    string? ExpandCollapseState = null,
    bool? IsSelected = null,
    int? ValueLength = null);

/// <summary>
/// Invoke-effect verdict. <see cref="Reason"/> is exactly one bounded,
/// constant reason code (see <see cref="DesktopInvokeEffectVerification"/>);
/// it never contains a state value, element name, automation id, or any
/// other caller-supplied text, so a secret placed in a state string cannot
/// echo here.
/// </summary>
public sealed record DesktopInvokeEffectAssessment(
    bool Verified,
    string Reason);

/// <summary>
/// Pure, annotate-only foundation classifier that decides whether an Invoke
/// observably changed its target. This type is NOT yet consulted by
/// <c>FlaUiActionExecutor</c>, the observer, or any session: no existing
/// call site changes behavior in this slice, and executor wiring is a
/// separate Slice 2 lane. A <see langword="false"/> verdict means "unknown
/// effect", never "safe to retry".
///
/// A field diff counts ONLY if the field is present (non-null) in BOTH
/// states and changed, with two directional/value exceptions: selection
/// counts only on a false-to-true transition, and an expand/collapse change
/// involving <c>LeafNode</c> on either side never counts (a leaf has no
/// expandable state to change into or out of). State strings are caller-
/// supplied enum names compared ordinally.
///
/// When several field diffs qualify, the first code in this deterministic
/// order is reported: toggle, expand/collapse, selection, value length,
/// enabled. Disappearance and window-closed signals are consulted ONLY
/// when the after state is null. Reason codes (all bounded constants,
/// well under 64 characters):
/// <list type="bullet">
/// <item><c>toggle-changed</c> (verified): ToggleState present on both
/// sides and different.</item>
/// <item><c>expandcollapse-changed</c> (verified): ExpandCollapseState
/// present on both sides, different, and neither side is LeafNode.</item>
/// <item><c>selection-changed</c> (verified): IsSelected present on both
/// sides with a false-to-true transition only; true-to-false never
/// counts.</item>
/// <item><c>value-length-changed</c> (verified): ValueLength present on
/// both sides and different. Only the length integer is compared; value
/// contents are never supplied or examined.</item>
/// <item><c>enabled-changed</c> (verified): IsEnabled present on both
/// sides and flipped.</item>
/// <item><c>target-disappeared</c> (verified): after state is null,
/// windowClosed is false, and targetDisappeared is true.</item>
/// <item><c>window-closed</c> (verified): after state is null and
/// windowClosed is true (checked before target-disappeared).</item>
/// <item><c>no-effect</c> (not verified): both states present but no
/// field diff qualified.</item>
/// <item><c>inconclusive</c> (not verified): before state is null, or
/// after state is null with neither disappearance nor window-closed
/// signal. A null before state dominates every other signal.</item>
/// </list>
/// </summary>
public static class DesktopInvokeEffectVerification
{
    public static DesktopInvokeEffectAssessment Assess(
        DesktopTargetState? before,
        DesktopTargetState? after,
        bool targetDisappeared,
        bool windowClosed)
    {
        if (before is null)
            return new DesktopInvokeEffectAssessment(false, "inconclusive");

        if (after is null)
        {
            if (windowClosed)
                return new DesktopInvokeEffectAssessment(true, "window-closed");
            if (targetDisappeared)
                return new DesktopInvokeEffectAssessment(true, "target-disappeared");
            return new DesktopInvokeEffectAssessment(false, "inconclusive");
        }

        if (before.ToggleState is not null &&
            after.ToggleState is not null &&
            !string.Equals(before.ToggleState, after.ToggleState, StringComparison.Ordinal))
        {
            return new DesktopInvokeEffectAssessment(true, "toggle-changed");
        }

        if (before.ExpandCollapseState is not null &&
            after.ExpandCollapseState is not null &&
            !string.Equals(before.ExpandCollapseState, after.ExpandCollapseState, StringComparison.Ordinal) &&
            !string.Equals(before.ExpandCollapseState, "LeafNode", StringComparison.Ordinal) &&
            !string.Equals(after.ExpandCollapseState, "LeafNode", StringComparison.Ordinal))
        {
            return new DesktopInvokeEffectAssessment(true, "expandcollapse-changed");
        }

        if (before.IsSelected == false && after.IsSelected == true)
            return new DesktopInvokeEffectAssessment(true, "selection-changed");

        if (before.ValueLength is not null &&
            after.ValueLength is not null &&
            before.ValueLength.Value != after.ValueLength.Value)
        {
            return new DesktopInvokeEffectAssessment(true, "value-length-changed");
        }

        if (before.IsEnabled is not null &&
            after.IsEnabled is not null &&
            before.IsEnabled.Value != after.IsEnabled.Value)
        {
            return new DesktopInvokeEffectAssessment(true, "enabled-changed");
        }

        return new DesktopInvokeEffectAssessment(false, "no-effect");
    }
}
