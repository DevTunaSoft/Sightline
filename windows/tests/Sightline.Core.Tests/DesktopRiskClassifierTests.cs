using System.Text.Json;
using Sightline.Core;
using Xunit;

namespace Sightline.Core.Tests;

public sealed class DesktopRiskClassifierTests
{
    private const string DefaultRef = "w:42:g1:e1";

    private static SemanticElement Element(
        string? name = "Full name",
        string? automationId = "NameBox",
        string controlType = "Edit",
        bool isEnabled = true,
        string @ref = DefaultRef) =>
        new(@ref, name, automationId, controlType, isEnabled, 1);

    private static SemanticSnapshot Snapshot(
        IReadOnlyList<SemanticElement> elements, bool truncated = false) =>
        new("s1", 42, 100, DateTimeOffset.UtcNow, elements, truncated, null);

    private static SemanticSnapshot SnapshotOf(SemanticElement element, bool truncated = false) =>
        Snapshot([element], truncated);

    private static SemanticAction Invoke(string @ref = DefaultRef) =>
        new(SemanticActionKind.Invoke, @ref);

    private static SemanticAction SetValue(string value = "typed", string @ref = DefaultRef) =>
        new(SemanticActionKind.SetValue, @ref, value);

    private static void AssertBlocked(DesktopRiskAssessment assessment, string reasonFragment)
    {
        Assert.Equal(DesktopRiskTier.Blocked, assessment.Tier);
        Assert.NotEmpty(assessment.Reasons);
        Assert.Contains(assessment.Reasons, reason => reason.Contains(reasonFragment, StringComparison.Ordinal));
        AssertReasonsBounded(assessment);
    }

    private static void AssertReasonsBounded(DesktopRiskAssessment assessment)
    {
        Assert.True(assessment.Reasons.Count <= DesktopRiskClassifier.MaxReasons, "Reasons exceed bound.");
        Assert.All(assessment.Reasons, reason =>
        {
            Assert.False(string.IsNullOrWhiteSpace(reason));
            Assert.True(reason.Length <= 64, "Reason string exceeds bound.");
        });
        if (assessment.Tier != DesktopRiskTier.Normal)
            Assert.NotEmpty(assessment.Reasons);
        else
            Assert.Empty(assessment.Reasons);
    }

    // --- Blocked: snapshot integrity ---

    [Fact]
    public void Truncated_snapshot_is_blocked() =>
        AssertBlocked(
            DesktopRiskClassifier.Classify(SnapshotOf(Element(), truncated: true), Element(), Invoke()),
            "snapshot-truncated");

    [Fact]
    public void Null_elements_snapshot_is_blocked()
    {
        var snapshot = new SemanticSnapshot("s1", 42, 100, DateTimeOffset.UtcNow, null!, false, null);
        AssertBlocked(
            DesktopRiskClassifier.Classify(snapshot, Element(), Invoke()),
            "snapshot-elements-null");
    }

    [Theory]
    [InlineData("snapshot")]
    [InlineData("element")]
    [InlineData("action")]
    public void Null_input_is_blocked(string which)
    {
        var element = Element();
        var assessment = which switch
        {
            "snapshot" => DesktopRiskClassifier.Classify(null, element, Invoke()),
            "element" => DesktopRiskClassifier.Classify(SnapshotOf(element), null, Invoke()),
            _ => DesktopRiskClassifier.Classify(SnapshotOf(element), element, null)
        };
        Assert.Equal(DesktopRiskTier.Blocked, assessment.Tier);
        Assert.Contains(assessment.Reasons, reason => reason.Contains("null", StringComparison.Ordinal));
        AssertReasonsBounded(assessment);
    }

    [Fact]
    public void Duplicate_ref_in_snapshot_is_blocked()
    {
        var first = Element(name: "First");
        var duplicate = Element(name: "Second");
        AssertBlocked(
            DesktopRiskClassifier.Classify(Snapshot([first, duplicate]), first, Invoke()),
            "duplicate-element-ref");
    }

    [Fact]
    public void Element_ref_absent_from_snapshot_is_blocked()
    {
        var element = Element();
        var other = Element(name: "Other", @ref: "w:42:g1:e2");
        AssertBlocked(
            DesktopRiskClassifier.Classify(Snapshot([other]), element, Invoke()),
            "element-ref-not-in-snapshot");
    }

    [Fact]
    public void Action_ref_mismatching_element_is_blocked()
    {
        var element = Element();
        AssertBlocked(
            DesktopRiskClassifier.Classify(SnapshotOf(element), element, Invoke("w:42:g1:e99")),
            "action-element-ref-mismatch");
    }

    // --- Blocked: hard gates mirroring the executor ---

    [Theory]
    [InlineData("Password")]
    [InlineData("New password")]
    [InlineData("Card number")]
    public void Sensitive_by_name_metadata_is_blocked(string name)
    {
        var element = Element(name: name, automationId: "InputBox");
        AssertBlocked(
            DesktopRiskClassifier.Classify(SnapshotOf(element), element, SetValue()),
            "sensitive-control-metadata");
    }

    [Theory]
    [InlineData("new_password")]
    [InlineData("card-number")]
    public void Sensitive_by_automation_id_metadata_is_blocked(string automationId)
    {
        var element = Element(name: "Input", automationId: automationId);
        AssertBlocked(
            DesktopRiskClassifier.Classify(SnapshotOf(element), element, SetValue()),
            "sensitive-control-metadata");
    }

    [Fact]
    public void Live_password_true_is_blocked()
    {
        var element = Element();
        var live = new DesktopLiveSignals(IsPasswordKnown: true, IsPassword: true);
        AssertBlocked(
            DesktopRiskClassifier.Classify(SnapshotOf(element), element, SetValue(), live),
            "sensitive-live-password");
    }

    [Fact]
    public void Live_password_unknown_sentinel_is_blocked_like_executor_default_true()
    {
        var element = Element();
        var live = new DesktopLiveSignals(IsPasswordKnown: false, IsPassword: false);
        AssertBlocked(
            DesktopRiskClassifier.Classify(SnapshotOf(element), element, SetValue(), live),
            "sensitive-live-password-unknown");
    }

    [Fact]
    public void Live_password_known_false_value_is_not_blocked()
    {
        var element = Element();
        var live = new DesktopLiveSignals(IsPasswordKnown: true, IsPassword: false);
        var assessment = DesktopRiskClassifier.Classify(SnapshotOf(element), element, SetValue(), live);
        Assert.Equal(DesktopRiskTier.Normal, assessment.Tier);
        AssertReasonsBounded(assessment);
    }

    [Fact]
    public void Absent_live_signals_rely_on_metadata_only()
    {
        var element = Element();
        Assert.Equal(
            DesktopRiskTier.Normal,
            DesktopRiskClassifier.Classify(SnapshotOf(element), element, SetValue(), null).Tier);
        Assert.Equal(
            DesktopRiskTier.Normal,
            DesktopRiskClassifier.Classify(SnapshotOf(element), element, SetValue(), new DesktopLiveSignals()).Tier);
    }

    [Fact]
    public void Disabled_element_is_blocked()
    {
        var element = Element(isEnabled: false);
        AssertBlocked(
            DesktopRiskClassifier.Classify(SnapshotOf(element), element, Invoke()),
            "element-disabled");
    }

    [Theory]
    // name, automationId
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData(" ", "")]
    [InlineData(null, "  ")]
    public void Unidentifiable_element_is_blocked(string? name, string? automationId)
    {
        var element = Element(name: name, automationId: automationId);
        AssertBlocked(
            DesktopRiskClassifier.Classify(SnapshotOf(element), element, Invoke()),
            "element-unidentifiable");
    }

    [Fact]
    public void Oversized_name_is_blocked()
    {
        var element = Element(name: new string('a', DesktopRiskClassifier.MaxNameChars + 1));
        AssertBlocked(
            DesktopRiskClassifier.Classify(SnapshotOf(element), element, Invoke()),
            "element-name-oversized");
    }

    [Fact]
    public void Oversized_automation_id_is_blocked()
    {
        var element = Element(automationId: new string('a', DesktopRiskClassifier.MaxAutomationIdChars + 1));
        AssertBlocked(
            DesktopRiskClassifier.Classify(SnapshotOf(element), element, Invoke()),
            "element-automationid-oversized");
    }

    [Fact]
    public void Name_and_automation_id_at_bounds_are_not_blocked_for_size()
    {
        var element = Element(
            name: new string('a', DesktopRiskClassifier.MaxNameChars),
            automationId: new string('b', DesktopRiskClassifier.MaxAutomationIdChars));
        var assessment = DesktopRiskClassifier.Classify(SnapshotOf(element), element, SetValue());
        Assert.Equal(DesktopRiskTier.Normal, assessment.Tier);
        AssertReasonsBounded(assessment);
    }

    [Theory]
    [InlineData("invoke-with-value")]
    [InlineData("setvalue-without-value")]
    [InlineData("unknown-kind")]
    [InlineData("oversized-ref")]
    public void Invalid_action_is_blocked(string which)
    {
        var element = Element();
        var action = which switch
        {
            "invoke-with-value" => new SemanticAction(SemanticActionKind.Invoke, DefaultRef, "unexpected"),
            "setvalue-without-value" => new SemanticAction(SemanticActionKind.SetValue, DefaultRef),
            "unknown-kind" => new SemanticAction((SemanticActionKind)999, DefaultRef),
            _ => new SemanticAction(SemanticActionKind.Invoke, new string('w', DesktopActionValidation.MaxRefChars + 1))
        };
        AssertBlocked(
            DesktopRiskClassifier.Classify(SnapshotOf(element), element, action),
            "action-invalid");
    }

    [Fact]
    public void Live_missing_invoke_pattern_is_blocked()
    {
        var element = Element(controlType: "Button");
        AssertBlocked(
            DesktopRiskClassifier.Classify(
                SnapshotOf(element), element, Invoke(),
                new DesktopLiveSignals(HasInvokePattern: false)),
            "live-invoke-pattern-unavailable");
    }

    [Theory]
    [InlineData("readonly")]
    [InlineData("not-writable")]
    public void Live_unwritable_value_is_blocked(string which)
    {
        var element = Element();
        var live = which == "readonly"
            ? new DesktopLiveSignals(IsReadOnlyValue: true)
            : new DesktopLiveSignals(HasValuePatternWritable: false);
        var assessment = DesktopRiskClassifier.Classify(SnapshotOf(element), element, SetValue(), live);
        Assert.Equal(DesktopRiskTier.Blocked, assessment.Tier);
        Assert.Contains(assessment.Reasons, reason => reason.Contains("live-", StringComparison.Ordinal));
        AssertReasonsBounded(assessment);
    }

    [Fact]
    public void Readonly_signal_is_irrelevant_to_invoke()
    {
        var element = Element(controlType: "Button");
        var assessment = DesktopRiskClassifier.Classify(
            SnapshotOf(element), element, Invoke(),
            new DesktopLiveSignals(IsReadOnlyValue: true));
        Assert.Equal(DesktopRiskTier.Normal, assessment.Tier);
    }

    // --- Critical: destructive advisory + Invoke ---

    [Theory]
    [InlineData("Delete")]
    [InlineData("DELETE item")]
    [InlineData("delete Forever")]
    [InlineData("Remove")]
    [InlineData("Empty trash")]
    [InlineData("Purge all")]
    public void Destructive_button_invoke_is_critical(string name)
    {
        var element = Element(name: name, automationId: "Btn1", controlType: "Button");
        var assessment = DesktopRiskClassifier.Classify(SnapshotOf(element), element, Invoke());
        Assert.Equal(DesktopRiskTier.Critical, assessment.Tier);
        Assert.Contains(assessment.Reasons, reason => reason.Contains("destructive-advisory", StringComparison.Ordinal));
        AssertReasonsBounded(assessment);
    }

    [Fact]
    public void Automation_id_only_advisory_invoke_is_critical()
    {
        var element = Element(name: "PushButton", automationId: "DeleteButton", controlType: "MenuItem");
        var assessment = DesktopRiskClassifier.Classify(SnapshotOf(element), element, Invoke());
        Assert.Equal(DesktopRiskTier.Critical, assessment.Tier);
        AssertReasonsBounded(assessment);
    }

    [Fact]
    public void Name_only_advisory_invoke_is_critical()
    {
        var element = Element(name: "Trash", automationId: "Btn42", controlType: "Button");
        var assessment = DesktopRiskClassifier.Classify(SnapshotOf(element), element, Invoke());
        Assert.Equal(DesktopRiskTier.Critical, assessment.Tier);
        AssertReasonsBounded(assessment);
    }

    // --- High: destructive advisory + SetValue ---

    [Theory]
    [InlineData("Pay now")]
    [InlineData("Send message")]
    [InlineData("Overwrite value")]
    [InlineData("PAY")]
    [InlineData("send")]
    public void Destructive_setvalue_is_high(string name)
    {
        var element = Element(name: name, automationId: "EditBox");
        var assessment = DesktopRiskClassifier.Classify(SnapshotOf(element), element, SetValue());
        Assert.Equal(DesktopRiskTier.High, assessment.Tier);
        Assert.Contains(assessment.Reasons, reason => reason.Contains("destructive-advisory", StringComparison.Ordinal));
        AssertReasonsBounded(assessment);
    }

    [Fact]
    public void Automation_id_only_advisory_setvalue_is_high()
    {
        var element = Element(name: "Message", automationId: "SendBox");
        var assessment = DesktopRiskClassifier.Classify(SnapshotOf(element), element, SetValue());
        Assert.Equal(DesktopRiskTier.High, assessment.Tier);
        AssertReasonsBounded(assessment);
    }

    // --- Normal ---

    [Fact]
    public void Plain_textbox_setvalue_is_normal()
    {
        var element = Element(name: "Search", automationId: "QueryBox");
        var assessment = DesktopRiskClassifier.Classify(SnapshotOf(element), element, SetValue());
        Assert.Equal(DesktopRiskTier.Normal, assessment.Tier);
        AssertReasonsBounded(assessment);
    }

    [Theory]
    [InlineData("Button", "OK")]
    [InlineData("Button", "Refresh")]
    [InlineData("MenuItem", "Help")]
    public void Plain_button_invoke_is_normal(string controlType, string name)
    {
        var element = Element(name: name, automationId: "Btn1", controlType: controlType);
        var assessment = DesktopRiskClassifier.Classify(SnapshotOf(element), element, Invoke());
        Assert.Equal(DesktopRiskTier.Normal, assessment.Tier);
        AssertReasonsBounded(assessment);
    }

    [Fact]
    public void Blocked_tier_outranks_destructive_advisory()
    {
        // Truncated snapshot + destructive label: Blocked wins, advisory is not reported.
        var element = Element(name: "Delete", automationId: "Btn1", controlType: "Button");
        var assessment = DesktopRiskClassifier.Classify(SnapshotOf(element, truncated: true), element, Invoke());
        Assert.Equal(DesktopRiskTier.Blocked, assessment.Tier);
        Assert.DoesNotContain(assessment.Reasons, reason => reason.Contains("destructive", StringComparison.Ordinal));
    }

    // --- No secret echo / bounded output ---

    [Theory]
    [InlineData("normal")]
    [InlineData("high")]
    [InlineData("blocked")]
    public void Action_value_canary_never_echoes_into_output(string scenario)
    {
        const string canary = "synthetic-canary-secret-7311";
        var (element, action, expectedTier) = scenario switch
        {
            "normal" => (Element(name: "Notes", automationId: "NotesBox"), SetValue(canary), DesktopRiskTier.Normal),
            "high" => (Element(name: "Send message", automationId: "SendBox"), SetValue(canary), DesktopRiskTier.High),
            _ => (Element(name: "Password", automationId: "PwBox"), SetValue(canary), DesktopRiskTier.Blocked)
        };
        var assessment = DesktopRiskClassifier.Classify(SnapshotOf(element), element, action);
        Assert.Equal(expectedTier, assessment.Tier);
        var exported = JsonSerializer.Serialize(assessment);
        Assert.DoesNotContain(canary, exported);
        Assert.DoesNotContain(canary, string.Join(";", assessment.Reasons));
        AssertReasonsBounded(assessment);
    }
}
