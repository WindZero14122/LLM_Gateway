using System.Text;
using System.Text.Json;
using LLMGateway.Core.Usage;

namespace LLMGateway.Core;

public static class BailianSystemOneProtocol
{
    public const string Endpoint = "https://{WorkspaceId}.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/systemone";
    public const string DefaultModel = "decision-model";
    private const string HostSuffix = ".cn-beijing.maas.aliyuncs.com";
    private const string Path = "/compatible-mode/v1/systemone";

    public static bool IsEndpoint(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsolutePath != Path || !uri.IdnHost.EndsWith(HostSuffix, StringComparison.OrdinalIgnoreCase)) return false;
        var workspace = uri.IdnHost[..^HostSuffix.Length];
        return workspace.Length is > 0 and <= 63 && char.IsAsciiLetterOrDigit(workspace[0]) &&
            char.IsAsciiLetterOrDigit(workspace[^1]) && workspace.All(static c => char.IsAsciiLetterOrDigit(c) || c == '-');
    }

    public static bool IsRoute(Provider provider, ProviderModel model) =>
        DecisionModelProtocolPolicy.IsSupported(provider.Protocol) ||
        (model.ProtocolOverride is { } protocol && DecisionModelProtocolPolicy.IsSupported(protocol)) ||
        DecisionModelProtocolPolicy.IsDecisionModel(model.ModelTypes, model.PrimaryModelType);

    public static bool IsRoute(Provider provider, ProviderModel model, UpstreamProtocol protocol) =>
        protocol == UpstreamProtocol.SystemOne &&
        (provider.Protocol == UpstreamProtocol.SystemOne || model.ProtocolOverride == UpstreamProtocol.SystemOne);

    public static string ReadModel(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ValidateRequest(document.RootElement);
    }

    public static string BuildRequest(string json, string upstreamModel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(upstreamModel);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        ValidateRequest(root);
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (property.NameEquals("model")) writer.WriteString("model", upstreamModel);
                else property.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, checked((int)output.Length));
    }

    public static bool IsValidResponse(string requestJson, string responseJson)
    {
        try
        {
            using var request = JsonDocument.Parse(requestJson);
            using var response = JsonDocument.Parse(responseJson);
            var root = response.RootElement;
            if (!TryObject(root, "answers", out var answers) || !HasUniqueProperties(root) ||
                root.TryGetProperty("error", out _) || !HasUniqueProperties(answers)) return false;
            if (!TryObject(request.RootElement, "questions", out var questions) ||
                answers.EnumerateObject().Count() != questions.EnumerateObject().Count()) return false;
            foreach (var question in questions.EnumerateObject())
            {
                if (!TryObject(answers, question.Name, out var answer) || !HasUniqueProperties(answer) ||
                    !TryString(question.Value, "type", out var type) || !TryString(answer, "type", out var answerType) ||
                    answerType != type || !ValidateAnswer(question.Value, answer, type)) return false;
            }
            return true;
        }
        catch (JsonException) { return false; }
    }

    public static UsageTokens ReadUsage(string responseJson)
    {
        try
        {
            using var document = JsonDocument.Parse(responseJson);
            if (!TryObject(document.RootElement, "usage", out var usage)) return UsageTokens.Unknown;
            return new UsageTokens(ReadCount(usage, "input_tokens"), null, null,
                ReadCount(usage, "output_tokens"), null, ReadCount(usage, "total_tokens"));
        }
        catch (JsonException) { return UsageTokens.Unknown; }
    }

    private static string ValidateRequest(JsonElement root)
    {
        if (!TryString(root, "model", out var model) || !HasUniqueProperties(root))
            throw new ArgumentException("A unique nonempty model is required.", "model");
        if (root.TryGetProperty("stream", out _))
            throw new ArgumentException("System One does not accept streaming options.", "stream");
        if (!root.TryGetProperty("state", out var state) || state.ValueKind is not (JsonValueKind.Object or JsonValueKind.String or JsonValueKind.Array))
            throw new ArgumentException("A System One state object, string or array is required.", "state");
        if (!TryObject(root, "questions", out var questions) || questions.EnumerateObject().Count() is < 1 or > 16 || !HasUniqueProperties(questions))
            throw new ArgumentException("System One requires one to sixteen uniquely named questions.", "questions");
        foreach (var question in questions.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(question.Name) || !TryString(question.Value, "type", out var type) ||
                !HasUniqueProperties(question.Value) || type is not ("choice" or "noul" or "score"))
                throw new ArgumentException("Expected a choice, noul or score question.", "questions");
            if (type == "choice" && (!TryObject(question.Value, "criteria", out var criteria) ||
                criteria.EnumerateObject().Count() is < 1 or > 255 || !HasUniqueProperties(criteria) ||
                criteria.EnumerateObject().Any(static p => string.IsNullOrWhiteSpace(p.Name) || p.Value.ValueKind != JsonValueKind.String)))
                throw new ArgumentException("Choice questions require one to 255 named criteria.", "questions");
            if (type == "score" && (!question.Value.TryGetProperty("criteria", out var scale) ||
                scale.ValueKind != JsonValueKind.Array || scale.GetArrayLength() is < 2 or > 255 ||
                scale.EnumerateArray().Any(static value => value.ValueKind != JsonValueKind.String)))
                throw new ArgumentException("Score questions require an ordered criteria array.", "questions");
        }
        return model;
    }

    private static bool ValidateAnswer(JsonElement question, JsonElement answer, string type)
    {
        if (answer.TryGetProperty("confidence", out var confidence) && !IsProbability(confidence)) return false;
        if (type == "choice")
        {
            if (!TryObject(question, "criteria", out var criteria) || !TryString(answer, "choice", out var choice) ||
                !criteria.TryGetProperty(choice, out _)) return false;
            return !answer.TryGetProperty("probabilities", out var probabilities) ||
                IsDistribution(probabilities, criteria.EnumerateObject().Count(), name => criteria.TryGetProperty(name, out _));
        }
        if (type == "noul") return answer.TryGetProperty("noul", out var decision) && IsProbability(decision);
        if (type != "score" || !question.TryGetProperty("criteria", out var scale) || scale.ValueKind != JsonValueKind.Array ||
            !answer.TryGetProperty("score", out var score) || score.ValueKind != JsonValueKind.Number ||
            !score.TryGetDouble(out var number) || !double.IsFinite(number)) return false;
        var count = scale.GetArrayLength();
        return number >= 0 && number <= count - 1 &&
            (!answer.TryGetProperty("probabilities", out var distribution) || IsDistribution(distribution, count,
                name => int.TryParse(name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index) &&
                    index >= 0 && index < count && name == index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    private static bool IsDistribution(JsonElement probabilities, int count, Func<string, bool> contains) =>
        probabilities.ValueKind == JsonValueKind.Object && HasUniqueProperties(probabilities) &&
        probabilities.EnumerateObject().Count() == count &&
        probabilities.EnumerateObject().All(p => contains(p.Name) && IsProbability(p.Value)) &&
        Math.Abs(probabilities.EnumerateObject().Sum(static p => p.Value.GetDouble()) - 1d) <= 0.02;

    private static bool HasUniqueProperties(JsonElement value) =>
        value.EnumerateObject().Select(static property => property.Name).Distinct(StringComparer.Ordinal).Count() == value.EnumerateObject().Count();

    private static bool TryObject(JsonElement parent, string name, out JsonElement value)
    {
        value = default;
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;
    }

    private static bool TryString(JsonElement parent, string name, out string value)
    {
        value = string.Empty;
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var property) ||
            property.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(property.GetString())) return false;
        value = property.GetString()!;
        return true;
    }

    private static bool IsProbability(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && number is >= 0 and <= 1;

    private static long? ReadCount(JsonElement usage, string name) =>
        usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var count) && count >= 0 ? count : null;
}
