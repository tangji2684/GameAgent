using System.Net;
using System.Text;
using System.Text.Json;
using GameAgent.Core.Models;
using GameAgent.Core.Providers;
using GameAgent.Core.Settings;
using Xunit;

namespace GameAgent.Core.Tests;

public class SettingsTests
{
    [Fact]
    public void Defaults_MatchTheRequestedBaseline()
    {
        var s = new AgentSettings().Normalize();
        Assert.Equal(5.0, s.ObserveHz);
        Assert.Equal(30, s.ActionHz);
        Assert.Equal(168, s.ContextLengthK);
        Assert.Equal(AgentMode.Adaptive, s.Mode);
        Assert.Equal(ModelProvider.Ollama, s.ProviderKind);
        Assert.Equal("http://127.0.0.1:11434", s.BaseUrl);
        Assert.Contains("优先保证生存", s.GamePrompt);
    }

    [Fact]
    public void Normalize_ClampsAndAlignsValues()
    {
        var s = new AgentSettings
        {
            ObserveHz = 99,
            ActionHz = 1,
            ContextLengthK = 170,
            BaseUrl = "  http://localhost:11434///  ",
            SelectedModel = "  qwen2.5vl:7b ",
            Provider = "OpenAI",
            ExtraBodyJson = "  {}  "
        }.Normalize();

        Assert.Equal(10.0, s.ObserveHz);
        Assert.Equal(5, s.ActionHz);
        Assert.Equal(168, s.ContextLengthK); // 170 按 8K 对齐到 168
        Assert.Equal("http://localhost:11434", s.BaseUrl);
        Assert.Equal("qwen2.5vl:7b", s.SelectedModel);
        Assert.Equal(ModelProvider.OpenAICompatible, s.ProviderKind);
        Assert.Equal("openai", s.Provider);

        Assert.Equal(8, new AgentSettings { ContextLengthK = 1 }.Normalize().ContextLengthK);
        Assert.Equal(256, new AgentSettings { ContextLengthK = 9999 }.Normalize().ContextLengthK);
        Assert.Equal(0.5, new AgentSettings { ObserveHz = 0.01 }.Normalize().ObserveHz);
        Assert.Equal(60, new AgentSettings { ActionHz = 500 }.Normalize().ActionHz);
    }

    [Fact]
    public void Json_RoundTripsAndFallsBackOnGarbage()
    {
        var s = new AgentSettings
        {
            ObserveHz = 7.5,
            ActionHz = 45,
            ContextLengthK = 40,
            Mode = AgentMode.Instant,
            GamePrompt = "只测试中文提示词\n第二行",
            Provider = "openai",
            BaseUrl = "http://localhost:8000/v1",
            ApiKey = "sk-test",
            ExtraBodyJson = "{\"chat_template_kwargs\":{\"enable_thinking\":\"__THINK__\"}}",
            SelectedModel = "qwen3-vl",
            LastProcessKey = "123:game.exe"
        }.Normalize();

        var json = SettingsStore.ToJson(s);
        Assert.Contains("\"observeHz\": 7.5", json);
        Assert.Contains("只测试中文提示词", json); // 未转义成 \uXXXX

        var back = SettingsStore.FromJson(json).Normalize();
        Assert.Equal(7.5, back.ObserveHz);
        Assert.Equal(45, back.ActionHz);
        Assert.Equal(40, back.ContextLengthK);
        Assert.Equal(AgentMode.Instant, back.Mode);
        Assert.Equal("只测试中文提示词\n第二行", back.GamePrompt);
        Assert.Equal("openai", back.Provider);
        Assert.Equal("sk-test", back.ApiKey);
        Assert.Equal(s.ExtraBodyJson, back.ExtraBodyJson);
        Assert.Equal("qwen3-vl", back.SelectedModel);

        var fallback = SettingsStore.FromJson("not json").Normalize();
        Assert.Equal(5.0, fallback.ObserveHz);
        Assert.Equal(168, fallback.ContextLengthK);
    }

    [Fact]
    public void SaveAndLoad_WorkWithAtomicReplace()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gameagent-tests-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "nested", "settings.json");
        try
        {
            var s = new AgentSettings { ObserveHz = 6.5, ActionHz = 25, ContextLengthK = 24 }.Normalize();
            SettingsStore.Save(path, s);
            SettingsStore.Save(path, s); // 第二次覆盖旧的临时文件路径
            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + ".tmp"));
            var loaded = SettingsStore.Load(path);
            Assert.Equal(6.5, loaded.ObserveHz);
            Assert.Equal(25, loaded.ActionHz);
            Assert.Equal(24, loaded.ContextLengthK);
            Assert.Equal(168, SettingsStore.Load(Path.Combine(dir, "missing.json")).ContextLengthK);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Validators_CheckUrlAndExtraBody()
    {
        Assert.True(SettingsValidator.TryValidateBaseUrl("http://127.0.0.1:11434", out _));
        Assert.True(SettingsValidator.TryValidateBaseUrl("https://api.example.com/v1", out _));
        Assert.False(SettingsValidator.TryValidateBaseUrl("localhost:11434", out var e1));
        Assert.Contains("http", e1);
        Assert.False(SettingsValidator.TryValidateBaseUrl("ftp://x", out _));

        Assert.True(SettingsValidator.TryValidateExtraBody("", out _));
        Assert.True(SettingsValidator.TryValidateExtraBody("{\"chat_template_kwargs\":{\"enable_thinking\":\"__THINK__\"}}", out _));
        Assert.False(SettingsValidator.TryValidateExtraBody("[1,2]", out var e2));
        Assert.Contains("JSON 对象", e2);
        Assert.False(SettingsValidator.TryValidateExtraBody("{oops", out var e3));
        Assert.Contains("不是合法 JSON", e3);
    }
}

public class ProviderEndpointsTests
{
    [Theory]
    [InlineData("http://127.0.0.1:11434", "http://127.0.0.1:11434")]
    [InlineData("http://127.0.0.1:11434/", "http://127.0.0.1:11434")]
    [InlineData("http://127.0.0.1:11434/v1", "http://127.0.0.1:11434")]
    [InlineData("http://127.0.0.1:11434/v1/chat/completions", "http://127.0.0.1:11434")]
    [InlineData("http://127.0.0.1:11434/api", "http://127.0.0.1:11434")]
    public void OllamaNativeBase_Normalizes(string input, string expected)
    {
        Assert.Equal(expected, ProviderEndpoints.OllamaNativeBase(input));
        Assert.Equal(expected + "/v1/chat/completions", ProviderEndpoints.OllamaChatUrl(input));
        Assert.Equal(expected + "/api/tags", ProviderEndpoints.OllamaTagsUrl(input));
    }

    [Theory]
    [InlineData("http://localhost:8000", "http://localhost:8000/v1")]
    [InlineData("http://localhost:8000/", "http://localhost:8000/v1")]
    [InlineData("http://localhost:8000/v1", "http://localhost:8000/v1")]
    [InlineData("http://localhost:8000/v1/", "http://localhost:8000/v1")]
    [InlineData("http://localhost:8000/v1/chat/completions", "http://localhost:8000/v1")]
    public void OpenAiApiBase_Normalizes(string input, string expected)
    {
        Assert.Equal(expected, ProviderEndpoints.OpenAiApiBase(input));
        Assert.Equal(expected + "/chat/completions", ProviderEndpoints.OpenAiChatUrl(input));
        Assert.Equal(expected + "/models", ProviderEndpoints.OpenAiModelsUrl(input));
    }
}
