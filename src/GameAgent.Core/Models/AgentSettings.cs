namespace GameAgent.Core.Models;

/// <summary>
/// 应用配置。所有字段都允许在运行期间调整（进程与模型除外），
/// 必须经过 <see cref="Normalize"/> 清洗后再使用。
/// </summary>
public sealed class AgentSettings
{
    public const double MinObserveHz = 0.5;
    public const double MaxObserveHz = 10.0;
    public const int MinActionHz = 5;
    public const int MaxActionHz = 60;
    public const int MinContextK = 8;
    public const int MaxContextK = 256;
    public const int ContextStepK = 8;

    public const string DefaultGamePrompt =
        "你正在直接游玩这款游戏。请先看画面与 HUD，确认角色状态、位置和当前目标，再决定下一步操作。\n" +
        "优先保证生存与任务进度：不要在原地反复做无效动作；如果连续两次尝试没有效果，就换一种做法。";

    /// <summary>画面读取频率（Hz），默认 5。</summary>
    public double ObserveHz { get; set; } = 5.0;

    /// <summary>键鼠执行节拍（Hz），默认 30。</summary>
    public int ActionHz { get; set; } = 30;

    /// <summary>上下文预算（千 tokens），默认 168K。</summary>
    public int ContextLengthK { get; set; } = 168;

    public AgentMode Mode { get; set; } = AgentMode.Adaptive;

    public string GamePrompt { get; set; } = DefaultGamePrompt;

    /// <summary>"ollama" 或 "openai"。</summary>
    public string Provider { get; set; } = "ollama";

    public string BaseUrl { get; set; } = "http://127.0.0.1:11434";

    public string ApiKey { get; set; } = string.Empty;

    /// <summary>可选：合并进 /v1/chat/completions 请求体的 JSON 对象（例如 vLLM 的 chat_template_kwargs）。</summary>
    public string ExtraBodyJson { get; set; } = string.Empty;

    public string SelectedModel { get; set; } = string.Empty;

    /// <summary>界面语言："zh-CN" 或 "en-US"；空字符串表示默认（简体中文）。</summary>
    public string UiLanguage { get; set; } = string.Empty;

    /// <summary>上次选择的窗口，格式为 "pid:processName"。</summary>
    public string LastProcessKey { get; set; } = string.Empty;

    public double Temperature { get; set; } = 0.25;

    public ModelProvider ProviderKind
    {
        get => string.Equals(Provider, "openai", StringComparison.OrdinalIgnoreCase)
            ? ModelProvider.OpenAICompatible
            : ModelProvider.Ollama;
        set => Provider = value == ModelProvider.OpenAICompatible ? "openai" : "ollama";
    }

    public AgentSettings Clone() => new()
    {
        ObserveHz = ObserveHz,
        ActionHz = ActionHz,
        ContextLengthK = ContextLengthK,
        Mode = Mode,
        GamePrompt = GamePrompt,
        Provider = Provider,
        BaseUrl = BaseUrl,
        ApiKey = ApiKey,
        ExtraBodyJson = ExtraBodyJson,
        SelectedModel = SelectedModel,
        UiLanguage = UiLanguage,
        LastProcessKey = LastProcessKey,
        Temperature = Temperature
    };

    /// <summary>钳制范围、补齐空值，返回自身（便于链式调用）。</summary>
    public AgentSettings Normalize()
    {
        ObserveHz = Math.Clamp(Math.Round(ObserveHz * 10) / 10.0, MinObserveHz, MaxObserveHz);
        ActionHz = Math.Clamp(ActionHz, MinActionHz, MaxActionHz);

        // 上下文长度按 8K 对齐，落在 [8K, 256K]。
        var aligned = (int)Math.Round(ContextLengthK / (double)ContextStepK) * ContextStepK;
        ContextLengthK = Math.Clamp(aligned, MinContextK, MaxContextK);

        if (!Enum.IsDefined(typeof(AgentMode), Mode)) Mode = AgentMode.Adaptive;
        GamePrompt = string.IsNullOrWhiteSpace(GamePrompt) ? DefaultGamePrompt : GamePrompt.Trim();

        Provider = ProviderKind == ModelProvider.OpenAICompatible ? "openai" : "ollama";
        if (string.IsNullOrWhiteSpace(BaseUrl))
            BaseUrl = ProviderKind == ModelProvider.OpenAICompatible
                ? "http://127.0.0.1:8000/v1"
                : "http://127.0.0.1:11434";
        BaseUrl = BaseUrl.Trim().TrimEnd('/');
        ApiKey = (ApiKey ?? string.Empty).Trim();
        ExtraBodyJson = (ExtraBodyJson ?? string.Empty).Trim();
        SelectedModel = (SelectedModel ?? string.Empty).Trim();
        UiLanguage = string.IsNullOrWhiteSpace(UiLanguage)
            ? string.Empty
            : (UiLanguage.Trim().StartsWith("en", StringComparison.OrdinalIgnoreCase) ? "en-US" : "zh-CN");
        LastProcessKey ??= string.Empty;
        Temperature = Math.Clamp(Temperature, 0.0, 1.0);
        return this;
    }
}
