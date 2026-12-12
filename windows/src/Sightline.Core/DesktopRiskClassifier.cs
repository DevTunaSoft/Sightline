namespace Sightline.Core;

/// <summary>
/// Risk tiers for one observed desktop element/action pair. Vocabulary mirrors
/// the browser safety gate levels in <c>extension/safety-gate.js</c>
/// (<c>blocked</c>/<c>critical</c>/<c>high</c>/<c>normal</c>).
/// </summary>
public enum DesktopRiskTier
{
    Blocked,
    Critical,
    High,
    Normal
}

/// <summary>
/// Optional live-provider signals the executor can supply later. Every field
/// is nullable: <see langword="null"/> means "not supplied for this call" and
/// carries no inference by itself, so supplying a partial signal set is safe
/// and adding fields later is additive. Explicit values have these semantics:
/// <list type="bullet">
/// <item><see cref="IsPasswordKnown"/> <see langword="false"/> is the unknown
/// sentinel: the executor could not read IsPassword, mirroring its fail-closed
/// default-true fallback, so the control is treated as sensitive.</item>
/// <item><see cref="IsPassword"/> <see langword="true"/> treats the control as
/// sensitive regardless of <see cref="IsPasswordKnown"/>.</item>
/// <item><see cref="IsReadOnlyValue"/> <see langword="true"/> blocks SetValue
/// only (irrelevant to Invoke); <see cref="HasInvokePattern"/>
/// <see langword="false"/> blocks Invoke only; <see cref="HasValuePatternWritable"/>
/// <see langword="false"/> blocks SetValue only. Any explicit negative signal
/// blocks even if another supplied signal contradicts it (fail-closed).</item>
/// </list>
/// </summary>
public sealed record DesktopLiveSignals(
    bool? IsPasswordKnown = null,
    bool? IsPassword = null,
    bool? IsReadOnlyValue = null,
    bool? HasInvokePattern = null,
    bool? HasValuePatternWritable = null);

/// <summary>
/// Classifier output. <see cref="Reasons"/> holds bounded, constant reason
/// codes only: no element name, automation id, or action value is ever copied
/// into a reason, so a secret placed in an action value cannot echo here.
/// Reasons are empty for <see cref="DesktopRiskTier.Normal"/> and non-empty
/// for every other tier.
/// </summary>
public sealed record DesktopRiskAssessment(
    DesktopRiskTier Tier,
    IReadOnlyList<string> Reasons);

/// <summary>
/// Pure, fail-closed desktop risk classifier (annotate-only foundation).
/// This type is NOT yet consulted by <c>FlaUiActionExecutor</c> or the GUI
/// approval window: no existing call site changes behavior in this lane, and
/// classifier output is advisory until a later slice wires executor policy
/// and GUI display. Advisory keyword absence never lowers a tier below
/// Normal and never grants allow by itself.
///
/// Hard blocks mirror the executor's pre-approval gates (invalid action,
/// sensitive control, disabled/unidentifiable target) plus snapshot
/// integrity (truncated/null elements, duplicate refs). Journal-pending is
/// executor state, not a classifier input, so it is deliberately absent here.
///
/// Keyword parity intent: the destructive-advisory vocabulary mirrors the
/// concepts in the browser gate's HIGH_IMPACT pattern
/// (<c>extension/safety-gate.js</c>: delete/remove/trash/erase/send/pay/...),
/// implemented as a Core-local case-insensitive substring list. Substrings
/// can over-match (for example "format" inside "information"); that is
/// acceptable because advisory only ever raises the tier. The browser gate
/// reserves critical for destructive clicks with explicit goal intent; this
/// classifier has no goal input, so Invoke + destructive advisory is the
/// critical proxy and SetValue + destructive advisory is capped at High.
///
/// <see cref="SemanticElement"/> carries no current-value length, so a
/// "SetValue overwrites a non-empty value" signal cannot be derived from the
/// snapshot and is omitted in this lane.
/// </summary>
public static class DesktopRiskClassifier
{
    public const int MaxNameChars = 256;
    public const int MaxAutomationIdChars = 128;
    public const int MaxReasons = 8;

    // Core-local destructive-advisory vocabulary (see class remarks).
    private static readonly string[] DestructiveAdvisoryKeywords =
    [
        "delete", "remove", "purge", "format", "pay", "send", "overwrite",
        "trash", "empty", "erase", "discard", "destroy", "unsubscribe",
        "checkout", "purchase", "buy", "submit", "publish", "transfer",
        "revoke", "reset", "deactivate", "authorize",
        "place order", "confirm order", "close account", "sign out",
        "log out", "clear all", "cancel subscription", "block sender",
        "report spam", "mark as spam", "archive all", "reject all"
    ];

    public static DesktopRiskAssessment Classify(
        SemanticSnapshot? snapshot,
        SemanticElement? element,
        SemanticAction? action,
        DesktopLiveSignals? live = null)
    {
        var blocked = new List<string>(MaxReasons);

        void AddBlocked(string reason)
        {
            if (blocked.Count < MaxReasons && !blocked.Contains(reason))
                blocked.Add(reason);
        }

        if (snapshot is null)
        {
            AddBlocked("snapshot-null");
        }
        else
        {
            if (snapshot.Truncated)
                AddBlocked("snapshot-truncated");
            if (snapshot.Elements is null)
                AddBlocked("snapshot-elements-null");
        }

        if (element is null)
            AddBlocked("element-null");

        if (action is null)
            AddBlocked("action-null");
        else if (!DesktopActionValidation.IsValid(action))
            AddBlocked("action-invalid");

        if (element is not null)
        {
            if (string.IsNullOrWhiteSpace(element.Ref))
                AddBlocked("element-ref-missing");
            if (!element.IsEnabled)
                AddBlocked("element-disabled");
            if (string.IsNullOrWhiteSpace(element.Name) &&
                string.IsNullOrWhiteSpace(element.AutomationId))
                AddBlocked("element-unidentifiable");
            if (element.Name is { Length: > MaxNameChars })
                AddBlocked("element-name-oversized");
            if (element.AutomationId is { Length: > MaxAutomationIdChars })
                AddBlocked("element-automationid-oversized");

            if (snapshot?.Elements is not null &&
                !string.IsNullOrWhiteSpace(element.Ref))
            {
                var occurrences = 0;
                foreach (var candidate in snapshot.Elements)
                {
                    if (candidate is not null &&
                        string.Equals(candidate.Ref, element.Ref, StringComparison.Ordinal))
                    {
                        occurrences++;
                        if (occurrences > 1)
                            break;
                    }
                }

                if (occurrences == 0)
                    AddBlocked("element-ref-not-in-snapshot");
                else if (occurrences > 1)
                    AddBlocked("duplicate-element-ref");
            }
        }

        if (element is not null && action is not null &&
            !string.IsNullOrWhiteSpace(element.Ref) &&
            !string.IsNullOrWhiteSpace(action.Ref) &&
            !string.Equals(element.Ref, action.Ref, StringComparison.Ordinal))
        {
            AddBlocked("action-element-ref-mismatch");
        }

        // Sensitive check only on length-bounded metadata: oversized values
        // are already Blocked above and must not reach the policy regex.
        var nameBounded = element?.Name is null or { Length: <= MaxNameChars };
        var automationIdBounded = element?.AutomationId is null or { Length: <= MaxAutomationIdChars };
        if (element is not null && nameBounded && automationIdBounded)
        {
            var passwordUnknown = live?.IsPasswordKnown == false;
            var passwordLive = live?.IsPassword == true;
            if (SensitiveControlPolicy.IsSensitive(
                    passwordUnknown || passwordLive, element.Name, element.AutomationId))
            {
                AddBlocked(passwordUnknown
                    ? "sensitive-live-password-unknown"
                    : passwordLive
                        ? "sensitive-live-password"
                        : "sensitive-control-metadata");
            }
        }

        if (action is not null && live is not null)
        {
            if (action.Kind == SemanticActionKind.Invoke &&
                live.HasInvokePattern == false)
                AddBlocked("live-invoke-pattern-unavailable");
            if (action.Kind == SemanticActionKind.SetValue)
            {
                if (live.IsReadOnlyValue == true)
                    AddBlocked("live-readonly-value");
                if (live.HasValuePatternWritable == false)
                    AddBlocked("live-value-pattern-unavailable");
            }
        }

        if (blocked.Count > 0)
            return new DesktopRiskAssessment(DesktopRiskTier.Blocked, blocked);

        // Blocked is empty only when snapshot, element, and action are all
        // non-null (each null case added a reason above).
        if (element is null || action is null)
            return new DesktopRiskAssessment(DesktopRiskTier.Blocked, ["classifier-incomplete-input"]);

        if (!HasDestructiveAdvisory(element.Name) &&
            !HasDestructiveAdvisory(element.AutomationId))
        {
            return new DesktopRiskAssessment(DesktopRiskTier.Normal, Array.Empty<string>());
        }

        return action.Kind == SemanticActionKind.Invoke
            ? new DesktopRiskAssessment(DesktopRiskTier.Critical, ["destructive-advisory-invoke"])
            : new DesktopRiskAssessment(DesktopRiskTier.High, ["destructive-advisory-set-value"]);
    }

    private static bool HasDestructiveAdvisory(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        // Lengths reaching here passed the bounded checks in Classify.
        foreach (var keyword in DestructiveAdvisoryKeywords)
        {
            if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
