using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameAgent.Core.Models;

namespace GameAgent.Core.Settings;

/// <summary>设置文件读写（%LocalAppData%\GameAgent\settings.json）。读取失败时回退到默认值，写入采用临时文件 + 原子替换。</summary>
public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static AgentSettings FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new AgentSettings().Normalize();
        try
        {
            var settings = JsonSerializer.Deserialize<AgentSettings>(json, Options) ?? new AgentSettings();
            return settings.Normalize();
        }
        catch (JsonException)
        {
            return new AgentSettings().Normalize();
        }
    }

    public static string ToJson(AgentSettings settings) => JsonSerializer.Serialize(settings, Options);

    public static AgentSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new AgentSettings().Normalize();
            return FromJson(File.ReadAllText(path));
        }
        catch (IOException)
        {
            return new AgentSettings().Normalize();
        }
        catch (UnauthorizedAccessException)
        {
            return new AgentSettings().Normalize();
        }
    }

    public static void Save(string path, AgentSettings settings)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temp = path + ".tmp";
        File.WriteAllText(temp, ToJson(settings));
        File.Move(temp, path, overwrite: true);
    }
}

public static class SettingsValidator
{
    public static bool TryValidateBaseUrl(string? url, out string error)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "服务地址必须是 http:// 或 https:// 开头的完整 URL。";
            return false;
        }
        error = string.Empty;
        return true;
    }

    /// <summary>附加请求参数必须是 JSON 对象；允许为空。占位符 "__THINK__"（动态思考=true / 瞬时=false）与 "__BUDGET__" 会在请求时替换。</summary>
    public static bool TryValidateExtraBody(string? json, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(json)) return true;
        try
        {
            var node = JsonNode.Parse(json);
            if (node is not JsonObject)
            {
                error = "附加请求参数必须是一个 JSON 对象，例如 {\"chat_template_kwargs\":{\"enable_thinking\":\"__THINK__\"}}。";
                return false;
            }
            return true;
        }
        catch (JsonException ex)
        {
            error = $"附加请求参数不是合法 JSON：{ex.Message}";
            return false;
        }
    }
}
