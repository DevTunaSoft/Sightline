using System.Text.Json;
using Sightline.Core;
using Xunit;

namespace Sightline.Core.Tests;

public sealed class DesktopInvokeEffectVerificationTests
{
    private static DesktopTargetState State(
        bool? isEnabled = null,
        string? toggleState = null,
        string? expandCollapseState = null,
        bool? isSelected = null,
        int? valueLength = null) =>
        new(
            IsEnabled: isEnabled,
            ToggleState: toggleState,
            ExpandCollapseState: expandCollapseState,
            IsSelected: isSelected,
            ValueLength: valueLength);

    private static DesktopTargetState Baseline() => State(
        isEnabled: true,
        toggleState: "Off",
        expandCollapseState: "Collapsed",
        isSelected: false,
        valueLength: 0);

    private static void AssertAssessment(
        DesktopInvokeEffectAssessment assessment, bool verified, string reason)
    {
        Assert.Equal(verified, assessment.Verified);
        Assert.Equal(reason, assessment.Reason);
        Assert.False(string.IsNullOrWhiteSpace(assessment.Reason));
        Assert.True(assessment.Reason.Length <= 64, "Reason string exceeds bound.");
    }

    // --- Each qualifying field diff counts ---

    [Theory]
    [InlineData("On", "Off")]
    [InlineData("Off", "On")]
    [InlineData("Off", "Indeterminate")]
    public void Toggle_change_is_verified(string before, string after) =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(
                State(toggleState: before), State(toggleState: after), false, false),
            true, "toggle-changed");

    [Theory]
    [InlineData("Collapsed", "Expanded")]
    [InlineData("Expanded", "Collapsed")]
    [InlineData("Collapsed", "PartiallyExpanded")]
    [InlineData("PartiallyExpanded", "Expanded")]
    public void ExpandCollapse_change_is_verified(string before, string after) =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(
                State(expandCollapseState: before), State(expandCollapseState: after), false, false),
            true, "expandcollapse-changed");

    [Fact]
    public void Selection_false_to_true_is_verified() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(
                State(isSelected: false), State(isSelected: true), false, false),
            true, "selection-changed");

    [Theory]
    [InlineData(0, 12)]
    [InlineData(12, 0)]
    [InlineData(3, 4)]
    public void ValueLength_change_is_verified(int before, int after) =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(
                State(valueLength: before), State(valueLength: after), false, false),
            true, "value-length-changed");

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void IsEnabled_flip_is_verified(bool before, bool after) =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(
                State(isEnabled: before), State(isEnabled: after), false, false),
            true, "enabled-changed");

    // --- No qualifying diff ---

    [Fact]
    public void Identical_states_are_no_effect() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(Baseline(), Baseline(), false, false),
            false, "no-effect");

    [Fact]
    public void All_null_fields_are_no_effect() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(State(), State(), false, false),
            false, "no-effect");

    [Fact]
    public void Selection_true_to_false_does_not_count() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(
                State(isSelected: true), State(isSelected: false), false, false),
            false, "no-effect");

    [Fact]
    public void ExpandCollapse_leafnode_before_does_not_count() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(
                State(expandCollapseState: "LeafNode"), State(expandCollapseState: "Expanded"), false, false),
            false, "no-effect");

    [Fact]
    public void ExpandCollapse_leafnode_after_does_not_count() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(
                State(expandCollapseState: "Collapsed"), State(expandCollapseState: "LeafNode"), false, false),
            false, "no-effect");

    [Fact]
    public void Disappearance_flags_are_ignored_when_after_state_present() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(Baseline(), Baseline(), true, true),
            false, "no-effect");

    // --- Null on one side: the field cannot count ---

    [Theory]
    [InlineData("toggle-null-before")]
    [InlineData("toggle-null-after")]
    [InlineData("expand-null-before")]
    [InlineData("expand-null-after")]
    [InlineData("selected-null-before")]
    [InlineData("selected-null-after")]
    [InlineData("valuelength-null-before")]
    [InlineData("valuelength-null-after")]
    [InlineData("enabled-null-before")]
    [InlineData("enabled-null-after")]
    public void Null_one_side_field_does_not_count(string which)
    {
        var assessment = which switch
        {
            "toggle-null-before" => DesktopInvokeEffectVerification.Assess(
                State(toggleState: null), State(toggleState: "On"), false, false),
            "toggle-null-after" => DesktopInvokeEffectVerification.Assess(
                State(toggleState: "Off"), State(toggleState: null), false, false),
            "expand-null-before" => DesktopInvokeEffectVerification.Assess(
                State(expandCollapseState: null), State(expandCollapseState: "Expanded"), false, false),
            "expand-null-after" => DesktopInvokeEffectVerification.Assess(
                State(expandCollapseState: "Collapsed"), State(expandCollapseState: null), false, false),
            "selected-null-before" => DesktopInvokeEffectVerification.Assess(
                State(isSelected: null), State(isSelected: true), false, false),
            "selected-null-after" => DesktopInvokeEffectVerification.Assess(
                State(isSelected: false), State(isSelected: null), false, false),
            "valuelength-null-before" => DesktopInvokeEffectVerification.Assess(
                State(valueLength: null), State(valueLength: 12), false, false),
            "valuelength-null-after" => DesktopInvokeEffectVerification.Assess(
                State(valueLength: 0), State(valueLength: null), false, false),
            "enabled-null-before" => DesktopInvokeEffectVerification.Assess(
                State(isEnabled: null), State(isEnabled: false), false, false),
            _ => DesktopInvokeEffectVerification.Assess(
                State(isEnabled: true), State(isEnabled: null), false, false)
        };
        AssertAssessment(assessment, false, "no-effect");
    }

    [Fact]
    public void Null_one_side_does_not_block_another_field_diff() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(
                State(toggleState: null, isEnabled: true),
                State(toggleState: "On", isEnabled: false), false, false),
            true, "enabled-changed");

    [Fact]
    public void Non_counting_selection_does_not_block_enabled_diff() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(
                State(isSelected: true, isEnabled: true),
                State(isSelected: false, isEnabled: false), false, false),
            true, "enabled-changed");

    [Fact]
    public void LeafNode_expandcollapse_does_not_block_toggle_diff() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(
                State(toggleState: "Off", expandCollapseState: "LeafNode"),
                State(toggleState: "On", expandCollapseState: "Expanded"), false, false),
            true, "toggle-changed");

    // --- Priority: toggle, expandcollapse, selection, valuelength, enabled ---

    [Fact]
    public void Toggle_wins_over_all_other_diffs() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(
                Baseline(),
                State(isEnabled: false, toggleState: "On", expandCollapseState: "Expanded",
                    isSelected: true, valueLength: 12),
                false, false),
            true, "toggle-changed");

    [Fact]
    public void ExpandCollapse_wins_over_selection_value_and_enabled() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(
                Baseline(),
                State(isEnabled: false, toggleState: "Off", expandCollapseState: "Expanded",
                    isSelected: true, valueLength: 12),
                false, false),
            true, "expandcollapse-changed");

    [Fact]
    public void Selection_wins_over_value_and_enabled() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(
                Baseline(),
                State(isEnabled: false, toggleState: "Off", expandCollapseState: "Collapsed",
                    isSelected: true, valueLength: 12),
                false, false),
            true, "selection-changed");

    [Fact]
    public void ValueLength_wins_over_enabled() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(
                Baseline(),
                State(isEnabled: false, toggleState: "Off", expandCollapseState: "Collapsed",
                    isSelected: false, valueLength: 12),
                false, false),
            true, "value-length-changed");

    // --- Missing after state ---

    [Fact]
    public void After_null_with_target_disappeared_is_verified() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(Baseline(), null, true, false),
            true, "target-disappeared");

    [Fact]
    public void After_null_with_window_closed_is_verified() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(Baseline(), null, false, true),
            true, "window-closed");

    [Fact]
    public void After_null_window_closed_wins_over_target_disappeared() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(Baseline(), null, true, true),
            true, "window-closed");

    [Fact]
    public void After_null_without_signals_is_inconclusive() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(Baseline(), null, false, false),
            false, "inconclusive");

    // --- Missing before state ---

    [Fact]
    public void Before_null_is_inconclusive_even_when_after_present() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(null, Baseline(), false, false),
            false, "inconclusive");

    [Fact]
    public void Before_null_is_inconclusive_even_with_disappearance_signals() =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(null, Baseline(), true, true),
            false, "inconclusive");

    // --- Null records themselves: no throw, before-null dominates ---

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Null_before_and_after_records_do_not_throw(bool disappeared, bool windowClosed) =>
        AssertAssessment(
            DesktopInvokeEffectVerification.Assess(null, null, disappeared, windowClosed),
            false, "inconclusive");

    // --- Bounded constant reasons / no state-value echo ---

    [Fact]
    public void All_reason_codes_are_bounded_constants()
    {
        string[] allowed =
        [
            "toggle-changed", "expandcollapse-changed", "selection-changed",
            "value-length-changed", "enabled-changed", "target-disappeared",
            "window-closed", "no-effect", "inconclusive"
        ];
        DesktopInvokeEffectAssessment[] assessments =
        [
            DesktopInvokeEffectVerification.Assess(
                State(toggleState: "Off"), State(toggleState: "On"), false, false),
            DesktopInvokeEffectVerification.Assess(
                State(expandCollapseState: "Collapsed"), State(expandCollapseState: "Expanded"), false, false),
            DesktopInvokeEffectVerification.Assess(
                State(isSelected: false), State(isSelected: true), false, false),
            DesktopInvokeEffectVerification.Assess(
                State(valueLength: 0), State(valueLength: 12), false, false),
            DesktopInvokeEffectVerification.Assess(
                State(isEnabled: true), State(isEnabled: false), false, false),
            DesktopInvokeEffectVerification.Assess(Baseline(), null, true, false),
            DesktopInvokeEffectVerification.Assess(Baseline(), null, false, true),
            DesktopInvokeEffectVerification.Assess(Baseline(), Baseline(), false, false),
            DesktopInvokeEffectVerification.Assess(null, Baseline(), false, false)
        ];
        Assert.Equal(allowed.Length, assessments.Length);
        for (var i = 0; i < allowed.Length; i++)
        {
            Assert.Equal(allowed[i], assessments[i].Reason);
            Assert.True(assessments[i].Reason.Length <= 64, "Reason string exceeds bound.");
        }
    }

    [Fact]
    public void Toggle_state_canary_never_echoes_into_output()
    {
        const string canary = "synthetic-canary-secret-7311";
        var assessment = DesktopInvokeEffectVerification.Assess(
            State(toggleState: canary + "-before"),
            State(toggleState: canary + "-after"), false, false);
        AssertAssessment(assessment, true, "toggle-changed");
        var exported = JsonSerializer.Serialize(assessment);
        Assert.DoesNotContain(canary, exported);
        Assert.DoesNotContain(canary, assessment.Reason);
    }

    [Fact]
    public void ExpandCollapse_state_canary_never_echoes_into_output()
    {
        const string canary = "synthetic-canary-secret-7311";
        var assessment = DesktopInvokeEffectVerification.Assess(
            State(expandCollapseState: "Collapsed-" + canary),
            State(expandCollapseState: "Expanded-" + canary), false, false);
        AssertAssessment(assessment, true, "expandcollapse-changed");
        var exported = JsonSerializer.Serialize(assessment);
        Assert.DoesNotContain(canary, exported);
        Assert.DoesNotContain(canary, assessment.Reason);
    }
}
