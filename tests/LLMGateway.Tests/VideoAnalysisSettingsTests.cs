using LLMGateway.Core.Video;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class VideoAnalysisSettingsTests
{
    [Fact]
    public async Task Stale_settings_snapshot_cannot_overwrite_a_concurrent_save()
    {
        var root = Path.Combine(Path.GetTempPath(), "VideoSettingsCasTests", Guid.NewGuid().ToString("N"));
        try
        {
            var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("data", root));
            await repository.InitializeAsync();
            var original = await repository.GetAppSettingsAsync(VideoAnalysisSettings.SettingKeys);
            Assert.All(original.Values, value => Assert.Null(value));
            var first = new VideoAnalysisSettings { TimeoutSeconds = 250 }.ToAppSettings();
            Assert.True(await repository.TrySetAppSettingsAsync(original, first));
            Assert.False(await repository.TrySetAppSettingsAsync(original, new VideoAnalysisSettings { TimeoutSeconds = 300 }.ToAppSettings()));
            var current = await repository.GetAppSettingsAsync(VideoAnalysisSettings.SettingKeys);
            Assert.Equal(250, VideoAnalysisSettings.Parse(current).TimeoutSeconds);
            Assert.True(await repository.TrySetAppSettingsAsync(current, new VideoAnalysisSettings { TimeoutSeconds = 300 }.ToAppSettings()));
            Assert.Equal("300", await repository.GetAppSettingAsync("Video.TimeoutSeconds"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Runtime_reload_marks_corrupt_configuration_and_preserves_last_valid_snapshot()
    {
        var root = Path.Combine(Path.GetTempPath(), "VideoRuntimeSettingsTests", Guid.NewGuid().ToString("N"));
        try
        {
            var directories = new LocalAppDataDirectoryProvider("data", root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            await repository.SetAppSettingsAsync(new VideoAnalysisSettings { ModelPublicId = "video", TimeoutSeconds = 200 }.ToAppSettings());
            await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            Assert.Null(runtime.VideoAnalysisSettingsError);
            Assert.Equal(200, runtime.VideoAnalysisSettings.TimeoutSeconds);
            await repository.SetAppSettingAsync("Video.ModelProfiles", "broken-json");
            await runtime.ReloadAsync();
            Assert.Equal("invalid_video_analysis_settings", runtime.VideoAnalysisSettingsError);
            Assert.Equal("video", runtime.VideoAnalysisSettings.ModelPublicId);
            Assert.Equal("broken-json", await repository.GetAppSettingAsync("Video.ModelProfiles"));
            await repository.SetAppSettingAsync("Video.ModelProfiles", "{}");
            await runtime.ReloadAsync();
            Assert.Null(runtime.VideoAnalysisSettingsError);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Defaults_do_not_claim_audio_and_validated_snapshots_are_independent()
    {
        var profiles = new Dictionary<string, VideoTransportProfile> { ["model"] = VideoTransportProfile.QwenOmni };
        var audio = new List<string> { "model" };
        var settings = (new VideoAnalysisSettings { ModelProfiles = profiles, AudioVerifiedModelIds = audio }).Validate();
        profiles["model"] = VideoTransportProfile.Generic;
        audio.Clear();
        Assert.Equal(VideoTransportProfile.QwenOmni, settings.ModelProfiles["model"]);
        Assert.Equal("model", Assert.Single(settings.AudioVerifiedModelIds));
        Assert.Empty(new VideoAnalysisSettings().AudioVerifiedModelIds);
        var defaults = VideoAnalysisSettings.Parse(new Dictionary<string, string?>());
        Assert.Null(defaults.ModelPublicId);
        Assert.Equal(6 * 1024 * 1024, defaults.MaxInlineBytes);
        Assert.Equal(1, defaults.MaxConcurrentRequests);
        Assert.Equal(120, defaults.TimeoutSeconds);
    }

    [Theory]
    [InlineData("Video.MaxInlineBytes", "6291457")]
    [InlineData("Video.MaxInlineBytes", "0")]
    [InlineData("Video.MaxConcurrentRequests", "5")]
    [InlineData("Video.TimeoutSeconds", "601")]
    [InlineData("Video.TimeoutSeconds", "NaN")]
    [InlineData("Video.ModelProfiles", "{")]
    [InlineData("Video.ModelProfiles", "null")]
    [InlineData("Video.ModelProfiles", "{\"m\":999}")]
    [InlineData("Video.ModelProfiles", "{\"m\":\"999\"}")]
    [InlineData("Video.ModelProfiles", "{\"m\":\"Automatic\",\"M\":\"Generic\"}")]
    [InlineData("Video.AudioVerifiedModels", "null")]
    [InlineData("Video.AudioVerifiedModels", "[\"m\",\"M\"]")]
    [InlineData("Video.AudioVerifiedModels", "[\"\"]")]
    [InlineData("Video.AudioVerifiedModels", "[null]")]
    public void Invalid_settings_are_rejected_instead_of_normalized_or_overwritten(string key, string value)
        => Assert.Throws<ArgumentException>(() => VideoAnalysisSettings.Parse(new Dictionary<string, string?> { [key] = value }));

    [Fact]
    public async Task Settings_roundtrip_atomically_and_direct_public_id_rename_preserves_selection()
    {
        var root = Path.Combine(Path.GetTempPath(), "VideoSettingsTests", Guid.NewGuid().ToString("N"));
        try
        {
            var directories = new LocalAppDataDirectoryProvider("data", root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            await repository.UpsertProviderAsync(new StoredProvider("provider", "Video", "https://example.invalid/v1", "dpapi:v1:a2V5", true, 0));
            await repository.UpsertProviderModelAsync(new StoredProviderModel("provider-model", "provider", "video", "Video", "{}", true, 0));
            var settings = new VideoAnalysisSettings
            {
                ModelPublicId = "old-video", MaxConcurrentRequests = 3, TimeoutSeconds = 240,
                ModelProfiles = new Dictionary<string, VideoTransportProfile> { ["provider-model"] = VideoTransportProfile.QwenOmni },
                AudioVerifiedModelIds = new[] { "provider-model" }
            };
            await repository.SetAppSettingsAsync(settings.ToAppSettings());
            var values = new Dictionary<string, string?>();
            foreach (var key in VideoAnalysisSettings.SettingKeys) values[key] = await repository.GetAppSettingAsync(key);
            var loaded = VideoAnalysisSettings.Parse(values);
            Assert.Equal(3, loaded.MaxConcurrentRequests);
            Assert.Equal(240, loaded.TimeoutSeconds);
            Assert.Equal(VideoTransportProfile.QwenOmni, loaded.ModelProfiles["provider-model"]);
            Assert.Equal("provider-model", Assert.Single(loaded.AudioVerifiedModelIds));
            var mapping = new StoredExposedModel("video-map", "old-video", "Video", "Direct", "provider-model", null, true, 0);
            await repository.UpsertExposedModelAsync(mapping);
            await repository.UpsertExposedModelAsync(mapping with { PublicModelId = "new-video" });
            Assert.Equal("new-video", await repository.GetAppSettingAsync("Video.AnalysisModel"));
            Assert.Equal(values["Video.ModelProfiles"], await repository.GetAppSettingAsync("Video.ModelProfiles"));
            Assert.Equal(values["Video.AudioVerifiedModels"], await repository.GetAppSettingAsync("Video.AudioVerifiedModels"));
            var providerModel = new StoredProviderModel("provider-model", "provider", "video", "Video", "{}", true, 0, PublicModelId: "provider-old");
            await repository.UpsertProviderModelAsync(providerModel);
            await repository.SetAppSettingAsync("Video.AnalysisModel", "provider-old");
            await repository.UpsertProviderModelAsync(providerModel with { PublicModelId = "provider-new" });
            Assert.Equal("provider-new", await repository.GetAppSettingAsync("Video.AnalysisModel"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
