namespace LlmHuddle.Core.Protocol;

public enum BusProviderKind
{
    Sqlite,
    Postgres,
    Http,
    Memory
}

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

[Flags]
public enum AgentRole
{
    None = 0,
    Coder = 1 << 0,
    Reviewer = 1 << 1,
    Architect = 1 << 2,
    Tester = 1 << 3,
    Coordinator = 1 << 4,
    All = Coder | Reviewer | Architect | Tester | Coordinator
}

public enum BillingMode
{
    LocalFree = 0,
    SubscriptionInteractive = 1,
    SubscriptionCli = 2,
    MeteredApi = 3
}

public enum MessageIntent
{
    Chat = 0,
    Handover = 1,
    ReviewRequest = 2,
    ReviewVerdict = 3,
    SwarmTask = 4,
    DebateTurn = 5,
    Checkpoint = 6,
    SystemEvent = 7
}

public enum DebateMove
{
    None = 0,
    Propose = 1,
    Challenge = 2,
    Evidence = 3,
    Concede = 4,
    Synthesize = 5
}

public enum ReviewState
{
    Draft = 0,
    PreflightFailed = 1,
    AwaitingReview = 2,
    ChangesRequested = 3,
    Approved = 4,
    EscalatedToHuman = 5
}

public enum FindingSeverity
{
    Nit = 0,
    Minor = 1,
    Major = 2,
    Blocking = 3
}

public enum SwarmTaskState
{
    Pending = 0,
    Ready = 1,
    Leased = 2,
    InReview = 3,
    Completed = 4,
    Failed = 5,
    Canceled = 6
}

public enum TaskComplexity
{
    LowMechanical = 0,
    StandardCoding = 1,
    AdversarialReview = 2,
    ArchitectureArbitration = 3
}
