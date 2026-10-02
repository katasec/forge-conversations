namespace ForgeMission.ConversationHost.Persistence;

/// <summary>
/// Fixed payload bounds shared by the grain's boundary validation and the event store's own
/// integrity backstop, so both sides check the SAME numbers rather than two independently
/// maintained magic constants.
/// </summary>
internal static class ConversationJsonLimits
{
    /// <summary>One event's JSON, UTF-8, bodies excluded (they are stored in Blob). An Azure Table string property holds at most 32K UTF-16
    /// code units (64 KiB), and a UTF-8 byte count is never smaller than the UTF-16 unit count, so
    /// 30 KiB always fits with margin (Phase 54, D13).</summary>
    internal const int MaxInlineEventJsonBytes = 30 * 1024;

    /// <summary>A start command's JSON, UTF-8. Kept on the <c>UserMessage</c> receipt row as a Table
    /// string property, so it must stay within the same 32K UTF-16 code-unit limit.</summary>
    internal const int MaxStartCommandJsonBytes = 32 * 1024;

    /// <summary>A Mission Conversation turn's model input, UTF-8: the goal plus the composed history
    /// JSON must fit this fixed budget; a body larger than it is left out of memory (Phase 54 B14,
    /// Phase 58).</summary>
    internal const int MaxMissionInputBytes = 32 * 1024;

    /// <summary>The serialized <c>ConversationState</c>, UTF-8, stored in binary chunks on the
    /// <c>s-state</c> row. Leaves margin below the 1 MiB Table entity limit.</summary>
    internal const int MaxStateJsonBytes = 960 * 1024;
}
