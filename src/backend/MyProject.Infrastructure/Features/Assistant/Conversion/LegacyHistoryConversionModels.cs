namespace MyProject.Infrastructure.Features.Assistant.Conversion;

/// <summary>One reviewed pairing of a legacy history owner with the membership the cutover created for that account.</summary>
/// <param name="AccountId">Account that owns the legacy conversations.</param>
/// <param name="MembershipId">Membership in the default workspace that receives them.</param>
internal sealed record LegacyHistoryMapping(Guid AccountId, Guid MembershipId);

/// <summary>
/// Input of <see cref="LegacyAssistantHistoryConversion.RunAsync"/>. Without decisions the run is a review: it does
/// every write and the post-check, then rolls back and reports the fingerprint and mapping to review. Apply needs
/// exactly what a review of the same state printed.
/// </summary>
/// <param name="RetentionCutoff">
/// UTC instant at or before which a legacy conversation counts as expired, as the legacy history would: now minus
/// the configured retention days, fixed at review time and passed again unchanged on apply. Expired conversations are
/// neither opened nor moved.
/// </param>
/// <param name="Apply">Commit the conversion. Requires both reviewed values.</param>
/// <param name="ReviewedFingerprint">The 64-character fingerprint a review printed, or null.</param>
/// <param name="ReviewedMappings">Every account to membership pairing a review printed, or null.</param>
internal sealed record LegacyHistoryConversionRequest(
    DateTime RetentionCutoff,
    bool Apply = false,
    string? ReviewedFingerprint = null,
    IReadOnlyList<LegacyHistoryMapping>? ReviewedMappings = null);

/// <summary>How a run ended.</summary>
internal enum LegacyHistoryConversionOutcome
{
    /// <summary>Everything ran and passed, then rolled back. Review the fingerprint, mapping and counts.</summary>
    Reviewed,

    /// <summary>The conversion committed.</summary>
    Applied,

    /// <summary>Nothing was written. <see cref="LegacyHistoryConversionReport.Refusal"/> says why.</summary>
    Refused
}

/// <summary>Why a run changed nothing. None of these carry content, keys or titles.</summary>
internal enum LegacyHistoryConversionRefusal
{
    /// <summary>Apply without both reviewed values, a malformed value, a duplicate account or a non-UTC cutoff.</summary>
    InvalidRequest,

    /// <summary>
    /// The connection is closed, already in a transaction, carries a directory scope, runs as a superuser or a role
    /// that bypasses row security, or the effective role does not own every table the run locks.
    /// </summary>
    UnsafeConnection,

    /// <summary>The workspace tables do not force row security, so the policies would not bind the writes.</summary>
    RowSecurityMissing,

    /// <summary>Another client is connected to the database.</summary>
    OtherClients,

    /// <summary>A lock was held by another session or the serializable transaction conflicted. Stop every client and retry.</summary>
    Busy,

    /// <summary>No single-workspace installation with exactly one receipt written by the workspace cutover.</summary>
    NotCutOver,

    /// <summary>
    /// The directory or legacy history changed after the cutover: the workspace is no longer pending, workspace
    /// receipts exist, a membership is an owner, suspended or approved, the membership count differs from the
    /// receipt, or a legacy conversation changed after it. Conversion must run before the API is activated.
    /// </summary>
    ChangedAfterCutover,

    /// <summary>
    /// A history owner's account no longer gets the treatment the cutover gave it: a verified non-operator without a
    /// membership, or an operator or unverified account with one. Refused rather than guessed.
    /// </summary>
    AccountStateChanged,

    /// <summary>
    /// A conversation that would move does not open with the history key for its owner, or its turns are not exactly
    /// 1 to its turn count. Also the result of a wrong key. <see cref="LegacyHistoryConversionReport.Problems"/>
    /// lists the conversation IDs.
    /// </summary>
    UnreadableHistory,

    /// <summary>A workspace conversation already holds a moved conversation's ID or slot.</summary>
    Collision,

    /// <summary>The reviewed fingerprint or mapping differs from the current state. Review the new report.</summary>
    ReviewMismatch,

    /// <summary>The written state or the row security definitions did not verify before commit.</summary>
    PostCheckFailed
}

/// <summary>Why a live legacy conversation stays where it is.</summary>
internal enum LegacyHistoryQuarantineReason
{
    /// <summary>The owner is a platform operator, which the cutover gives no membership.</summary>
    Operator,

    /// <summary>The owner was unverified or invited at cutover and has no membership.</summary>
    Unverified
}

/// <summary>A live legacy conversation left untouched in the legacy table.</summary>
/// <param name="ConversationId">The legacy conversation.</param>
/// <param name="AccountId">Its owner.</param>
/// <param name="Reason">Why it was not moved.</param>
internal sealed record LegacyHistoryQuarantine(Guid ConversationId, Guid AccountId, LegacyHistoryQuarantineReason Reason);

/// <summary>
/// Result of one run. Holds identifiers and counts only: no title, question, answer, ciphertext or key material,
/// so it can go to an operator console and a restricted change record.
/// </summary>
internal sealed record LegacyHistoryConversionReport
{
    /// <summary>How the run ended.</summary>
    public required LegacyHistoryConversionOutcome Outcome { get; init; }

    /// <summary>Why nothing was written, when <see cref="Outcome"/> is <see cref="LegacyHistoryConversionOutcome.Refused"/>.</summary>
    public LegacyHistoryConversionRefusal? Refusal { get; init; }

    /// <summary>SHA-256 over the evidence and every planned disposition, once the evidence was read.</summary>
    public string? Fingerprint { get; init; }

    /// <summary>The default workspace from the installation record, once read.</summary>
    public Guid? TenantId { get; init; }

    /// <summary>The cutover receipt the run accepted as evidence, once read.</summary>
    public Guid? CutoverReceiptId { get; init; }

    /// <summary>Every account to membership pairing the run moves history along, ordered by account.</summary>
    public IReadOnlyList<LegacyHistoryMapping> Mappings { get; init; } = [];

    /// <summary>Legacy conversations present when the run started.</summary>
    public int LegacyConversations { get; init; }

    /// <summary>Conversations moved into the workspace, or that would be on apply.</summary>
    public int Converted { get; init; }

    /// <summary>Turns moved with them.</summary>
    public int ConvertedTurns { get; init; }

    /// <summary>Expired conversations left untouched and unopened.</summary>
    public int Expired { get; init; }

    /// <summary>Live conversations left in the legacy table, with the reason for each.</summary>
    public IReadOnlyList<LegacyHistoryQuarantine> Quarantined { get; init; } = [];

    /// <summary>Conversation IDs behind an <see cref="LegacyHistoryConversionRefusal.UnreadableHistory"/> or
    /// <see cref="LegacyHistoryConversionRefusal.Collision"/> refusal.</summary>
    public IReadOnlyList<Guid> Problems { get; init; } = [];
}
