namespace BloodPulse.Services;

/// <summary>
/// Thread-safe medical operations audit log tracking logins, hospital blood announcements,
/// volunteer dispatches, arrivals, and confirmed donations.
/// </summary>
public sealed class AuditLogService
{
    private const int MaxEntries = 250;

    public sealed record AuditEventDto(
        int Id,
        DateTime TimestampUtc,
        string EventType,
        string ActorName,
        string ActorRole,
        int? EntityId,
        string Summary
    );

    private readonly object _lock = new();
    private readonly LinkedList<AuditEventDto> _events = new();
    private int _nextId = 1;

    public AuditLogService()
    {
        Record(
            eventType: "SYSTEM_STARTUP",
            actorName: "BloodPulse Core",
            actorRole: "system",
            entityId: null,
            summary: "Платформа экстренного донорства г. Кызылорда инициализирована."
        );
    }

    public AuditEventDto Record(
        string eventType,
        string actorName,
        string actorRole,
        int? entityId,
        string summary)
    {
        lock (_lock)
        {
            var entry = new AuditEventDto(
                Id: _nextId++,
                TimestampUtc: DateTime.UtcNow,
                EventType: eventType,
                ActorName: string.IsNullOrWhiteSpace(actorName) ? "System" : actorName.Trim(),
                ActorRole: string.IsNullOrWhiteSpace(actorRole) ? "system" : actorRole.Trim(),
                EntityId: entityId,
                Summary: summary.Trim()
            );

            _events.AddFirst(entry);
            while (_events.Count > MaxEntries)
            {
                _events.RemoveLast();
            }

            return entry;
        }
    }

    public List<AuditEventDto> GetRecent(int limit = 50)
    {
        int clamped = Math.Clamp(limit, 1, MaxEntries);
        lock (_lock)
        {
            return _events.Take(clamped).ToList();
        }
    }
}
