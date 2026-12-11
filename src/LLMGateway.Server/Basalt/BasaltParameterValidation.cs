using System.Globalization;
using System.Text.Json.Nodes;

namespace LLMGateway.Server.Basalt;

/// <summary>Public, value-free error safe to display next to the configuration editor.</summary>
public sealed class BasaltParameterException(string message) : ArgumentException(message) { }

internal static class BasaltParameterValidation
{
    public static void Validate(JsonObject root, bool independentProfiles = false)
    {
        var server = root["server"]!.AsObject();
        var engine = root["engine"]!.AsObject();
        ValidateBlock(server, "server");
        ValidateBlock(engine, "engine");
        if (independentProfiles) ValidateEffective(name => Find(engine, name), "engine");
        var models = root["models"]!.AsArray();
        for (var i = 0; i < models.Count; i++)
        {
            var row = models[i]!.AsObject();
            var location = $"models[{i}]";
            ValidateBlock(row, location);
            ValidateEffective(name => Find(row, name) ?? (independentProfiles ? null : Find(engine, name)), location);
        }
    }

    private static void ValidateEffective(Func<string, JsonNode?> effective, string location)
    {
        if (effective("kv-pool") is JsonValue pool && pool.TryGetValue<bool>(out var pooled) && !pooled &&
            (!Integer(effective("max-running"), out var slots) || slots < 2))
            throw Error(location, "kv-pool", "关闭 KV 池时，并发槽（max-running）至少为 2。");

        var devices = effective("gpu");
        var count = devices is JsonArray indices ? indices.Count :
            String(devices) is { } text ? (text.Trim().Equals("all", StringComparison.OrdinalIgnoreCase) ? null : (int?)text.Split(',').Length) :
            1;
        var mode = effective("gpu-mode");
        if (count > 1 && mode is null)
            throw Error(location, "gpu-mode", "指定多块 GPU 时须设置分工模式。");
        if (count == 1 && mode is not null)
            throw Error(location, "gpu-mode", "只选一块 GPU 时不需要分工模式。");
        if (effective("gpu-share") is { } share)
        {
            if (!GpuShares(share, out var shares) || count == 1 || (count.HasValue && shares != count.Value))
                throw Error(location, "gpu-share", "每块 GPU 需要一个正数权重，且不能只选一块 GPU。");
        }
    }

    private static void ValidateBlock(JsonObject block, string section)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, value) in block)
        {
            // Basalt v2 normalizes names before dispatching them.
            var name = key.ToLowerInvariant();
            if (!seen.Add(name))
                throw Error(section, name, "同一配置段中不能重复设置。");
            if (section == "server" && name is
                ("model" or "alias" or "gpu" or "gpu-mode" or "gpu-share" or "vision" or "max-running" or
                 "kv-pool" or "idle-sleep" or "idle-unload" or "fit-max-tokens" or "reasoning-effort" or
                 "max-context" or "kv" or "spec" or "drafter" or "ple-io" or "resident-experts" or
                 "adapt-every" or "adapt-swaps" or "adapt-decay" or "vram-reserve-mib"))
                throw Error(section, name, "应放到 engine 或模型条目中；model 和 alias 只能放在模型条目中。");
            if (section == "engine" && name is ("model" or "alias"))
                throw Error(section, name, "只能放在模型条目中。");
            string? expected = name switch
            {
                "max-context" or "pool-workers" or "ple-inflight" => InRange(value, 1) ? null : "应为正整数。",
                "max-running" => InRange(value, 1, 64) ? null : "应为 1–64 的整数。",
                "spec" => InRange(value, 0, 128) ? null : "应为 0–128 的整数。",
                "suffix-draft" or "ram-reserve-mib" or "checkpoint-pool-mib" or "adapt-every" or
                    "adapt-swaps" or "peer-adapt-swaps" or "kv-resident" =>
                    InRange(value, 0) ? null : "应为非负整数。",
                "vram-reserve-mib" => InRange(value, OperatingSystem.IsWindows() ? 256 : 128)
                    ? null : "应为整数，Windows 至少 256 MiB，Linux 至少 128 MiB。",
                "idle-unload" or "idle-sleep" => DecimalInRange(value, 0, double.MaxValue) ? null : "应为非负秒数。",
                "adapt-decay" => DecimalInRange(value, 0, 1) ? null : "应为 0–1 的数字。",
                "kv" => OneOf(value, "fp16", "int8", "fp8", "nvfp4", "q4_0", "k8v4", "k8v5")
                    ? null : "应为 FP16、INT8、FP8、NVFP4、Q4_0、K8V4 或 K8V5。",
                "drafter" => OneOf(value, "mtp", "dflash2") ? null : "应为 mtp 或 dflash2。",
                "ple-io" => OneOf(value, "direct", "ram") ? null : "应为 direct 或 ram。",
                "gpu-mode" => OneOf(value, "peer", "split", "tensor", "pool") ? null : "应为 peer、split、tensor 或 pool。",
                "gpu-share" => GpuShares(value, out _) ? null : "应为多个正数，以数组或逗号分隔。",
                "gpu" => Gpu(value) ? null : "应为 GPU 编号、无重复的逗号分隔编号，或 all。",
                "vision" => InRange(value, 0) || OneOfServer(value, "off", "dynamic", "cpu") ||
                    (String(value) is { } vision && GpuIndex(vision.Trim(), out _))
                    ? null : "应为 off、dynamic、cpu 或非负 GPU 编号。",
                "reasoning-effort" => OneOf(value, "none", "low", "medium", "high", "xhigh", "max") ||
                    (String(value) is { } effort && OneOf(JsonValue.Create(effort.ToLowerInvariant()), "none", "low", "medium", "high", "xhigh", "max"))
                    ? null : "应为 none、low、medium、high、xhigh 或 max。",
                "resident-experts" or "fit-max-tokens" or "kv-pool" or "lazy" =>
                    value is JsonValue flag && flag.TryGetValue<bool>(out _) ? null : "应为 true 或 false。",
                // Basalt versions and model families can add extra options. The structural
                // format is checked for them; the selected Basalt runtime owns their meaning.
                _ => null
            };
            if (expected is not null)
                throw Error(section, name, expected);
        }
    }

    private static JsonNode? Find(JsonObject block, string name)
        => block.FirstOrDefault(item => string.Equals(item.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    private static BasaltParameterException Error(string section, string name, string explanation)
        => new($"配置参数 {section}.{name} 无效：{explanation}");

    private static bool Integer(JsonNode? node, out int number)
    {
        number = 0;
        return node is JsonValue scalar &&
            (scalar.TryGetValue<int>(out number) ||
             (scalar.TryGetValue<string>(out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number)));
    }

    private static bool InRange(JsonNode? node, int min, int max = int.MaxValue)
        => Integer(node, out var number) && number >= min && number <= max;

    private static bool DecimalInRange(JsonNode? node, double min, double max)
    {
        if (node is not JsonValue scalar) return false;
        if (!scalar.TryGetValue<double>(out var number))
        {
            if (scalar.TryGetValue<int>(out var integer)) number = integer;
            else if (!scalar.TryGetValue<string>(out var text) ||
                     !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)) return false;
        }
        return double.IsFinite(number) && number >= min && number <= max;
    }

    private static string? String(JsonNode? node)
        => node is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;

    private static bool OneOf(JsonNode? node, params string[] choices)
        => String(node) is { } text && choices.Contains(text, StringComparer.Ordinal);

    private static bool OneOfServer(JsonNode? node, params string[] choices)
        => String(node) is { } text && choices.Contains(text.Trim(), StringComparer.OrdinalIgnoreCase);

    private static bool GpuShares(JsonNode? node, out int count)
    {
        if (node is JsonArray list)
        {
            count = list.Count;
            return count > 0 && list.All(x => x is JsonValue scalar && !scalar.TryGetValue<string>(out _) &&
                DecimalInRange(x, double.Epsilon, double.MaxValue));
        }
        if (String(node) is { } text)
        {
            var pieces = text.Split(',');
            count = pieces.Length;
            return pieces.All(x => DecimalInRange(JsonValue.Create(x), double.Epsilon, double.MaxValue));
        }
        count = 1;
        return DecimalInRange(node, double.Epsilon, double.MaxValue);
    }


    private static bool GpuIndex(string text, out int index)
        => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out index);

    private static bool Gpu(JsonNode? node)
    {
        if (InRange(node, 0) || OneOfServer(node, "all"))
            return true;
        if (node is JsonArray list)
        {
            var listIndices = new HashSet<int>();
            return list.Count > 0 && list.All(part =>
                part is JsonValue scalar && scalar.TryGetValue<int>(out var index) && index >= 0 && listIndices.Add(index));
        }
        if (String(node) is not { } devices)
            return false;
        var indices = new HashSet<int>();
        return devices.Split(',').All(part => GpuIndex(part.Trim(), out var index) && indices.Add(index));
    }
}
