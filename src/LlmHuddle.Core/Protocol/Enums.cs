namespace LlmHuddle.Core.Protocol;

public enum ModelFamily
{
    Unknown = 0,
    Claude = 1,
    CodexGpt = 2,
    Gemini = 3,
    DeepSeek = 4,
    OpenRouter = 5,
    OllamaLocal = 6,
    Custom = 7
}

public enum BillingMode
{
    LocalFree = 0,
    SubscriptionInteractive = 1,
    SubscriptionCli = 2,
    MeteredApi = 3
}
