namespace DbOptimizer.Agent.Configuration;

public class AgentConfiguration
{
    public const string SectionName = "Agent";

    /// <summary>
    /// The base URL of the SqlBrain backend API.
    /// Example: https://api.sqlbrain.ai
    /// </summary>
    public string BackendUrl { get; set; } = string.Empty;

    /// <summary>
    /// The agent's API key issued by the SqlBrain backend on registration.
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// The connection string to the customer's SQL Server instance.
    /// </summary>
    public string SqlConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// How often the agent polls the backend for new jobs (in seconds).
    /// Default: 15 seconds.
    /// </summary>
    public int PollIntervalSeconds { get; set; } = 15;

    /// <summary>
    /// How often the agent sends a heartbeat to the backend (in seconds).
    /// Default: 60 seconds.
    /// </summary>
    public int HeartbeatIntervalSeconds { get; set; } = 60;

    /// <summary>
    /// Timeout for HTTP requests to the backend (in seconds).
    /// Default: 30 seconds.
    /// </summary>
    public int HttpTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Maximum result-set row count before exact checksum is replaced by a 3-band sampled checksum.
    /// Default: 10 000 rows.
    /// </summary>
    public int ChecksumRowThreshold { get; set; } = 10_000;

    /// <summary>
    /// Maximum average absolute difference allowed when comparing excluded floating-point column
    /// values (float, real, money) between original and optimized result sets.
    /// Default: 0.0001.
    /// </summary>
    public double FloatEpsilon { get; set; } = 0.0001;

    /// <summary>
    /// Maximum number of per-row hashes collected for order-independent comparison.
    /// Above this limit, order-independent hashing is skipped and 'RowHashCapExceeded'
    /// is reported as the validation skip reason when checksums don't match.
    /// Default: 500,000 (~4MB memory). Set to 0 to disable the cap.
    /// </summary>
    public int OrderIndependentHashRowLimit { get; set; } = 500_000;
}
