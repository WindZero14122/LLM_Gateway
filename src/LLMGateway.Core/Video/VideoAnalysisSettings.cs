using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;

namespace LLMGateway.Core.Video;

public enum VideoTransportProfile { Automatic, GeminiInline, QwenOmni, Generic }

/// <summary>Validated process-wide video limits and provider-model transport overrides.</summary>
public sealed record VideoAnalysisSettings
{
    public const int MaximumInlineBytes = 6 * 1024 * 1024;
    public static IReadOnlyList<string> SettingKeys { get; } = Array.AsReadOnly(new[]
    {
        "Video.AnalysisModel", "Video.MaxInlineBytes", "Video.MaxConcurrentRequests", "Video.TimeoutSeconds", "Video.ModelProfiles", "Video.AudioVerifiedModels"
    });
    public string? ModelPublicId { get; init; }
    public int MaxInlineBytes { get; init; } = MaximumInlineBytes;
    public int MaxConcurrentRequests { get; init; } = 1;
    public int TimeoutSeconds { get; init; } = 120;
    public IReadOnlyList<string> AudioVerifiedModelIds { get; init; } = Array.Empty<string>();
    public IReadOnlyDictionary<string, VideoTransportProfile> ModelProfiles { get; init; }
        = new ReadOnlyDictionary<string, VideoTransportProfile>(new Dictionary<string, VideoTransportProfile>());

    public VideoAnalysisSettings Validate()
    {
        if (MaxInlineBytes is < 1 or > MaximumInlineBytes || MaxConcurrentRequests is < 1 or > 4 ||
            TimeoutSeconds is < 1 or > 600 || ModelPublicId?.Length > 2048 || ModelProfiles is null || ModelProfiles.Count > 500 ||
            AudioVerifiedModelIds is null || AudioVerifiedModelIds.Count > 500)
            throw new ArgumentException("invalid_video_analysis_settings");
        var audioModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in AudioVerifiedModelIds)
            if (string.IsNullOrWhiteSpace(id) || id.Length > 2048 || id != id.Trim() || !audioModels.Add(id))
                throw new ArgumentException("invalid_video_audio_verified_models");
        var profiles = new Dictionary<string, VideoTransportProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in ModelProfiles)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || pair.Key != pair.Key.Trim() || pair.Key.Length > 2048 || !Enum.IsDefined(pair.Value) || !profiles.TryAdd(pair.Key, pair.Value))
                throw new ArgumentException("invalid_video_model_profiles");
        }
        return this with
        {
            ModelPublicId = string.IsNullOrWhiteSpace(ModelPublicId) ? null : ModelPublicId.Trim(),
            ModelProfiles = new ReadOnlyDictionary<string, VideoTransportProfile>(profiles),
            AudioVerifiedModelIds = Array.AsReadOnly(audioModels.ToArray())
        };
    }

    public static VideoAnalysisSettings Parse(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var profiles = new Dictionary<string, VideoTransportProfile>(StringComparer.OrdinalIgnoreCase);
        if (values.TryGetValue("Video.ModelProfiles", out var json) && !string.IsNullOrWhiteSpace(json))
        {
            if (json.Length > 131_072) throw new ArgumentException("invalid_video_model_profiles");
            try
            {
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != JsonValueKind.Object) throw new ArgumentException("invalid_video_model_profiles");
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (property.Value.ValueKind != JsonValueKind.String ||
                        !Enum.TryParse<VideoTransportProfile>(property.Value.GetString(), false, out var profile) ||
                        !Enum.IsDefined(profile) || !profiles.TryAdd(property.Name, profile))
                        throw new ArgumentException("invalid_video_model_profiles");
                }
            }
            catch (JsonException) { throw new ArgumentException("invalid_video_model_profiles"); }
        }
        IReadOnlyList<string> audioVerifiedModels = Array.Empty<string>();
        if (values.TryGetValue("Video.AudioVerifiedModels", out var audioJson) && !string.IsNullOrWhiteSpace(audioJson))
        {
            if (audioJson.Length > 131_072) throw new ArgumentException("invalid_video_audio_verified_models");
            try { audioVerifiedModels = JsonSerializer.Deserialize<string[]>(audioJson) ?? throw new ArgumentException("invalid_video_audio_verified_models"); }
            catch (JsonException) { throw new ArgumentException("invalid_video_audio_verified_models"); }
        }
        return new VideoAnalysisSettings
        {
            ModelPublicId = values.GetValueOrDefault("Video.AnalysisModel"),
            MaxInlineBytes = ReadInteger(values, "Video.MaxInlineBytes", MaximumInlineBytes),
            MaxConcurrentRequests = ReadInteger(values, "Video.MaxConcurrentRequests", 1),
            TimeoutSeconds = ReadInteger(values, "Video.TimeoutSeconds", 120),
            ModelProfiles = profiles,
            AudioVerifiedModelIds = audioVerifiedModels
        }.Validate();
    }

    public IReadOnlyDictionary<string, string> ToAppSettings()
    {
        var value = Validate();
        return new Dictionary<string, string>
        {
            ["Video.AnalysisModel"] = value.ModelPublicId ?? string.Empty,
            ["Video.MaxInlineBytes"] = value.MaxInlineBytes.ToString(CultureInfo.InvariantCulture),
            ["Video.MaxConcurrentRequests"] = value.MaxConcurrentRequests.ToString(CultureInfo.InvariantCulture),
            ["Video.TimeoutSeconds"] = value.TimeoutSeconds.ToString(CultureInfo.InvariantCulture),
            ["Video.ModelProfiles"] = JsonSerializer.Serialize(value.ModelProfiles.ToDictionary(pair => pair.Key, pair => pair.Value.ToString())),
            ["Video.AudioVerifiedModels"] = JsonSerializer.Serialize(value.AudioVerifiedModelIds)
        };
    }

    private static int ReadInteger(IReadOnlyDictionary<string, string?> values, string key, int fallback)
    {
        if (!values.TryGetValue(key, out var text) || string.IsNullOrWhiteSpace(text)) return fallback;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value : throw new ArgumentException("invalid_video_analysis_settings");
    }
}
