using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class CodexApprovalConfigurationInspectorTests
{
    [Fact]
    public void Reports_local_opt_in_without_claiming_account_availability()
    {
        var result = CodexApprovalConfigurationInspector.Inspect("approval_policy = 'on-request'\napprovals_reviewer = 'auto_review'\nsandbox_mode = 'workspace-write'\n");
        Assert.True(result.InspectionSucceeded);
        Assert.True(result.AutomaticReviewSelected);
        Assert.Equal("on-request", result.ApprovalPolicy);
        Assert.False(result.GuardianExplicitlyDisabled);
    }

    [Theory]
    [InlineData("features.guardian_approval = false")]
    [InlineData("[features]\nguardian_approval = false # local preference")]
    public void Finds_explicit_disable(string config)
        => Assert.True(CodexApprovalConfigurationInspector.Inspect(config).GuardianExplicitlyDisabled);

    [Fact]
    public void Ignores_quoted_examples_in_multiline_strings_and_tracks_profile_overrides()
    {
        var result = CodexApprovalConfigurationInspector.Inspect("instructions = '''\n[features]\nguardian_approval = false\n'''\n[profiles.work]\napprovals_reviewer = 'user'\n");
        Assert.True(result.InspectionSucceeded);
        Assert.False(result.GuardianExplicitlyDisabled);
        Assert.True(result.HasProfileOverrides);
        Assert.Null(result.Reviewer);
    }

    [Fact]
    public void Profile_feature_override_does_not_claim_a_root_disable()
    {
        var result = CodexApprovalConfigurationInspector.Inspect("[profiles.work.features]\nguardian_approval = false\n");
        Assert.True(result.HasProfileOverrides);
        Assert.False(result.GuardianExplicitlyDisabled);
    }

    [Theory]
    [InlineData("approvals_reviewer = 'user'\napprovals_reviewer = 'auto_review'")]
    [InlineData("instructions = '''\nunfinished")]
    public void Ambiguous_or_malformed_configuration_is_unknown(string config)
        => Assert.False(CodexApprovalConfigurationInspector.Inspect(config).InspectionSucceeded);
}
