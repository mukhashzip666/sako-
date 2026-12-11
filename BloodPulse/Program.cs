using System.Text.Json.Serialization;
using BloodPulse.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddSingleton<SqliteDatabaseService>();
builder.Services.AddSingleton<BloodCompatibilityService>();
builder.Services.AddSingleton<KyzylordaGeoService>();
builder.Services.AddSingleton<AuditLogService>();
builder.Services.AddSingleton<DonationAnalyticsService>();
builder.Services.AddSingleton<DonorNotificationService>();
builder.Services.AddSingleton<BloodPulseStore>();
builder.Services.AddSingleton<AuthService>();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

// --- Auth Endpoints ---

app.MapPost("/api/auth/login", (LoginRequestDto dto, AuthService auth, AuditLogService audit) =>
{
    var (session, error) = auth.Login(dto);
    if (error is not null)
        return Results.Json(new { error }, statusCode: StatusCodes.Status401Unauthorized);

    audit.Record("AUTH_LOGIN", session!.DisplayName, session.Role, session.DonorId, $"Вход в систему ({session.Phone}).");
    return Results.Ok(session);
});

app.MapPost("/api/auth/register", (RegisterVolunteerDto dto, BloodPulseStore store, AuthService auth, AuditLogService audit) =>
{
    var (session, error) = auth.RegisterVolunteer(dto, store);
    if (error is not null)
        return Results.BadRequest(new { error });

    audit.Record("AUTH_REGISTER", session!.DisplayName, session.Role, session.DonorId,
        $"Зарегистрирован волонтёр {session.DisplayName} ({session.BloodGroup}, {session.Address}).");
    return Results.Created($"/api/donors/{session.DonorId}", session);
});

app.MapGet("/api/auth/me", (HttpContext ctx, AuthService auth) =>
{
    var session = auth.GetSessionFromRequest(ctx);
    if (session is null)
        return Results.Json(new { error = "Требуется авторизация." }, statusCode: StatusCodes.Status401Unauthorized);

    return Results.Ok(session);
});

app.MapPost("/api/auth/logout", (HttpContext ctx, AuthService auth) =>
{
    auth.Logout(ctx);
    return Results.Ok(new { message = "Вы вышли из системы." });
});

// --- REST API Endpoints ---

app.MapGet("/api/stats", (BloodPulseStore store) =>
{
    return Results.Ok(store.GetStats());
});

app.MapGet("/api/requests", (BloodPulseStore store) =>
{
    return Results.Ok(store.GetAllRequestsWithResponses());
});

app.MapPost("/api/requests", (HttpContext ctx, CreateBloodRequestDto dto, BloodPulseStore store, AuthService auth, AuditLogService audit) =>
{
    var session = auth.GetSessionFromRequest(ctx);
    if (session is null)
        return Results.Json(new { error = "Войдите в кабинет больницы (+77771234567 / #doctor), чтобы объявить сбор." }, statusCode: StatusCodes.Status401Unauthorized);

    if (session.Role != "hospital")
        return Results.Json(new { error = "Только больница (пароль #doctor) может объявлять сбор доноров." }, statusCode: StatusCodes.Status403Forbidden);

    var (request, error) = store.CreateRequest(dto, session.DisplayName);
    if (error is not null)
        return Results.BadRequest(new { error });

    store.BuildBroadcastForRequest(request!.Id);

    audit.Record("REQUEST_CREATED", session.DisplayName, session.Role, request.Id,
        $"Опубликован сбор {request.BloodGroup} ({request.Urgency}) для «{request.HospitalName}».");
    return Results.Created($"/api/requests/{request.Id}", request);
});

app.MapGet("/api/requests/{id:int}/broadcast", (int id, BloodPulseStore store) =>
{
    var (broadcast, notFound) = store.BuildBroadcastForRequest(id);
    if (notFound)
        return Results.NotFound(new { error = $"Заявка #{id} не найдена." });

    return Results.Ok(broadcast);
});

app.MapGet("/api/notifications/my", (HttpContext ctx, AuthService auth, DonorNotificationService notifications) =>
{
    var session = auth.GetSessionFromRequest(ctx);
    if (session is null || !session.DonorId.HasValue)
        return Results.Ok(Array.Empty<DonorNotificationService.VolunteerInboxAlertDto>());

    return Results.Ok(notifications.GetAlertsForDonor(session.DonorId.Value));
});

app.MapGet("/api/requests/{id:int}/matches", (int id, BloodPulseStore store) =>
{
    var (matches, error, notFound) = store.GetMatchesForRequest(id);
    if (notFound)
        return Results.NotFound(new { error });
    if (error is not null)
        return Results.BadRequest(new { error });

    return Results.Ok(matches);
});

app.MapPost("/api/requests/{reqId:int}/volunteer", (HttpContext ctx, int reqId, CreateVolunteerResponseDto dto, BloodPulseStore store, AuthService auth, AuditLogService audit) =>
{
    var session = auth.GetSessionFromRequest(ctx);
    if (session is null)
        return Results.Json(new { error = "Войдите как волонтёр (+77771234567 / demo), чтобы откликнуться на заявку." }, statusCode: StatusCodes.Status401Unauthorized);

    var (response, error, notFound) = store.AddVolunteerResponse(reqId, dto);
    if (notFound)
        return Results.NotFound(new { error });
    if (error is not null)
        return Results.BadRequest(new { error });

    audit.Record("VOLUNTEER_DISPATCHED", response!.DonorName, session.Role, response.Id,
        $"Выехал по заявке #{reqId} (группа {response.DonorBloodGroup}, прибытие ~{response.EstimatedArrivalMinutes} мин).");
    return Results.Created($"/api/responses/{response!.Id}", response);
});

app.MapPatch("/api/responses/{responseId:int}/status", (HttpContext ctx, int responseId, UpdateResponseStatusDto dto, BloodPulseStore store, AuthService auth, AuditLogService audit) =>
{
    var session = auth.GetSessionFromRequest(ctx);
    if (session is null)
        return Results.Json(new { error = "Требуется авторизация для смены статуса." }, statusCode: StatusCodes.Status401Unauthorized);

    if (string.Equals(dto.Status, "Completed", StringComparison.OrdinalIgnoreCase) && session.Role != "hospital")
        return Results.Json(new { error = "Подтверждать сдачу крови может только дежурный врач больницы (пароль #doctor)." }, statusCode: StatusCodes.Status403Forbidden);

    var (result, error, notFound) = store.UpdateResponseStatus(responseId, dto, session.DisplayName);
    if (notFound)
        return Results.NotFound(new { error });
    if (error is not null)
        return Results.BadRequest(new { error });

    audit.Record("RESPONSE_STATUS_CHANGED", session.DisplayName, session.Role, responseId,
        $"Статус отклика #{responseId} изменён на {dto.Status}.");
    return Results.Ok(result);
});

app.MapGet("/api/donors", (BloodPulseStore store) =>
{
    return Results.Ok(store.GetAllDonors());
});

app.MapPost("/api/donors", (HttpContext ctx, CreateDonorDto dto, BloodPulseStore store, AuthService auth, AuditLogService audit) =>
{
    var session = auth.GetSessionFromRequest(ctx);
    if (session is null)
        return Results.Json(new { error = "Требуется авторизация для регистрации донора." }, statusCode: StatusCodes.Status401Unauthorized);

    var (donor, error) = store.CreateDonor(dto);
    if (error is not null)
        return Results.BadRequest(new { error });

    audit.Record("DONOR_REGISTERED", session.DisplayName, session.Role, donor!.Id,
        $"Зарегистрирован волонтёр {donor.FullName} ({donor.BloodGroup}).");
    return Results.Created($"/api/donors/{donor!.Id}", donor);
});

app.MapGet("/api/donations", (int? donorId, SqliteDatabaseService db) =>
{
    return Results.Ok(db.GetDonationHistory(donorId));
});

app.MapGet("/api/donations/my", (HttpContext ctx, AuthService auth, SqliteDatabaseService db) =>
{
    var session = auth.GetSessionFromRequest(ctx);
    if (session is null || !session.DonorId.HasValue)
        return Results.Ok(Array.Empty<SqliteDatabaseService.DonationHistoryRecord>());

    return Results.Ok(db.GetDonationHistory(session.DonorId.Value));
});

app.MapGet("/api/analytics/blood-supply", (BloodPulseStore store) =>
{
    return Results.Ok(store.GetSupplyReport());
});

app.MapGet("/api/analytics/sla-report", (BloodPulseStore store) =>
{
    return Results.Ok(store.GetSlaReport());
});

app.MapGet("/api/analytics/quarantine-schedule", (BloodPulseStore store) =>
{
    return Results.Ok(store.GetQuarantineSchedule());
});

app.MapGet("/api/hospitals/kyzylorda", (KyzylordaGeoService geo) =>
{
    return Results.Ok(geo.GetCatalog());
});

app.MapGet("/api/audit", (AuditLogService audit) =>
{
    return Results.Ok(audit.GetRecent(40));
});

app.Run("http://localhost:5055");

// ============================================================
// Domain Models & DTOs
// ============================================================

public sealed class Donor
{
    public int Id { get; set; }
    public string FullName { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public string BloodGroup { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public DateOnly LastDonationDate { get; set; }
    public bool IsAvailable { get; set; } = true;
}

public sealed class BloodRequest
{
    public int Id { get; set; }
    public string HospitalName { get; set; } = string.Empty;
    public string HospitalAddress { get; set; } = string.Empty;
    public string ContactPhone { get; set; } = string.Empty;
    public string BloodGroup { get; set; } = string.Empty;
    public int NeededDonors { get; set; }
    public string Urgency { get; set; } = "Urgent"; // Critical, Urgent, Planned
    public string Status { get; set; } = "Open";    // Open, Fulfilled
    public double Latitude { get; set; } = 44.8488;
    public double Longitude { get; set; } = 65.4823;
    public string PublishedBy { get; set; } = string.Empty;
    public string Announcement { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class VolunteerResponse
{
    public int Id { get; set; }
    public int RequestId { get; set; }
    public int DonorId { get; set; }
    public string DonorName { get; set; } = string.Empty;
    public string DonorPhone { get; set; } = string.Empty;
    public string DonorBloodGroup { get; set; } = string.Empty;
    public string MatchType { get; set; } = "Exact"; // Exact, Compatible
    public string Status { get; set; } = "OnTheWay"; // OnTheWay, Arrived, Completed, Cancelled
    public int EstimatedArrivalMinutes { get; set; } = 30;
    public string Note { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed record DonorViewDto(
    int Id,
    string FullName,
    string Address,
    string BloodGroup,
    string Phone,
    DateOnly LastDonationDate,
    bool IsAvailable,
    bool IsEligible,
    int DaysSinceLastDonation,
    int DaysUntilEligible,
    string EligibilityStatus
);

public sealed record MatchedDonorDto(
    int Id,
    string FullName,
    string Address,
    string BloodGroup,
    string Phone,
    DateOnly LastDonationDate,
    string MatchType,
    int DaysSinceLastDonation
);

public sealed record BloodRequestViewDto(
    int Id,
    string HospitalName,
    string HospitalAddress,
    string ContactPhone,
    string BloodGroup,
    int NeededDonors,
    string Urgency,
    string Status,
    double Latitude,
    double Longitude,
    string PublishedBy,
    string Announcement,
    DateTime CreatedAt,
    List<VolunteerResponse> Responses
);

public sealed record CreateBloodRequestDto(
    string HospitalName,
    string HospitalAddress,
    string ContactPhone,
    string BloodGroup,
    int NeededDonors,
    string Urgency,
    double? Latitude = null,
    double? Longitude = null,
    string? Announcement = null
);

public sealed record LoginRequestDto(
    string Phone,
    string Password,
    string? DisplayName
);

public sealed record RegisterVolunteerDto(
    string FullName,
    string Address,
    string BloodGroup,
    string Phone,
    string Password
);

public sealed record AuthSessionDto(
    string Token,
    string Phone,
    string Role,
    string DisplayName,
    int? DonorId = null,
    string? BloodGroup = null,
    string? Address = null
);

public sealed record CreateVolunteerResponseDto(
    int DonorId,
    int EstimatedArrivalMinutes,
    string? Note
);

public sealed record UpdateResponseStatusDto(
    string Status
);

public sealed record CreateDonorDto(
    string FullName,
    string BloodGroup,
    string Phone,
    DateOnly? LastDonationDate,
    bool? IsAvailable,
    string? Address = null
);

public sealed record DashboardStatsDto(
    int ActiveRequests,
    int CriticalRequests,
    int VolunteersOnTheWay,
    int VolunteersArrived,
    int EligibleDonors,
    int TotalDonors,
    int CompletedDonations
);

// ============================================================
// Medical Rules Engine (BloodRules)
// ============================================================

public static class BloodRules
{
    public const int MinimumDaysBetweenDonations = 60;

    public static readonly string[] ValidBloodGroups =
    [
        "O-", "O+", "A-", "A+", "B-", "B+", "AB-", "AB+"
    ];

    public static readonly string[] ValidUrgencies = ["Critical", "Urgent", "Planned"];
    public static readonly string[] ValidResponseStatuses = ["OnTheWay", "Arrived", "Completed", "Cancelled"];

    // Key: Recipient blood group -> Value: Compatible donor blood groups
    private static readonly Dictionary<string, HashSet<string>> CompatibilityMatrix = new(StringComparer.OrdinalIgnoreCase)
    {
        ["O-"]  = ["O-"],
        ["O+"]  = ["O+", "O-"],
        ["A-"]  = ["A-", "O-"],
        ["A+"]  = ["A+", "A-", "O+", "O-"],
        ["B-"]  = ["B-", "O-"],
        ["B+"]  = ["B+", "B-", "O+", "O-"],
        ["AB-"] = ["AB-", "A-", "B-", "O-"],
        ["AB+"] = ["AB+", "AB-", "A+", "A-", "B+", "B-", "O+", "O-"]
    };

    public static string? NormalizeBloodGroup(string? bloodGroup)
    {
        if (string.IsNullOrWhiteSpace(bloodGroup))
            return null;

        var trimmed = bloodGroup.Trim().ToUpperInvariant();
        return ValidBloodGroups.Contains(trimmed) ? trimmed : null;
    }

    public static int DaysSinceDonation(DateOnly lastDonationDate, DateOnly? referenceDate = null)
    {
        var today = referenceDate ?? DateOnly.FromDateTime(DateTime.Today);
        return Math.Max(0, today.DayNumber - lastDonationDate.DayNumber);
    }

    public static int DaysUntilEligible(Donor donor, DateOnly? referenceDate = null)
    {
        var daysSince = DaysSinceDonation(donor.LastDonationDate, referenceDate);
        return Math.Max(0, MinimumDaysBetweenDonations - daysSince);
    }

    public static bool IsDonorEligible(Donor donor, DateOnly? referenceDate = null)
    {
        if (!donor.IsAvailable)
            return false;

        return DaysSinceDonation(donor.LastDonationDate, referenceDate) >= MinimumDaysBetweenDonations;
    }

    public static string GetEligibilityLabel(Donor donor, DateOnly? referenceDate = null)
    {
        if (!donor.IsAvailable)
            return "Временно недоступен";

        var remaining = DaysUntilEligible(donor, referenceDate);
        return remaining == 0
            ? "Готов к сдаче"
            : $"Карантин: осталось {remaining} дн.";
    }

    /// <summary>
    /// Returns "Exact", "Compatible", or null if incompatible.
    /// </summary>
    public static string? GetCompatibility(string donorBloodGroup, string recipientBloodGroup)
    {
        var donorGroup = NormalizeBloodGroup(donorBloodGroup);
        var recipientGroup = NormalizeBloodGroup(recipientBloodGroup);

        if (donorGroup is null || recipientGroup is null)
            return null;

        if (!CompatibilityMatrix.TryGetValue(recipientGroup, out var allowedDonors))
            return null;

        if (!allowedDonors.Contains(donorGroup))
            return null;

        return string.Equals(donorGroup, recipientGroup, StringComparison.OrdinalIgnoreCase)
            ? "Exact"
            : "Compatible";
    }
}

// ============================================================
// In-Memory Thread-Safe Data Store & Seed Data
// ============================================================

public sealed class BloodPulseStore
{
    private readonly object _lock = new();
    private readonly SqliteDatabaseService _db;
    private readonly BloodCompatibilityService _compatibilityService;
    private readonly KyzylordaGeoService _geoService;
    private readonly DonationAnalyticsService _analyticsService;
    private readonly DonorNotificationService _notificationService;
    private readonly List<Donor> _donors = [];
    private readonly List<BloodRequest> _requests = [];
    private readonly List<VolunteerResponse> _responses = [];

    private int _nextDonorId = 1;
    private int _nextRequestId = 1;
    private int _nextResponseId = 1;

    public BloodPulseStore(
        SqliteDatabaseService db,
        BloodCompatibilityService compatibilityService,
        KyzylordaGeoService geoService,
        DonationAnalyticsService analyticsService,
        DonorNotificationService notificationService)
    {
        _db = db;
        _compatibilityService = compatibilityService;
        _geoService = geoService;
        _analyticsService = analyticsService;
        _notificationService = notificationService;

        if (_db.IsDatabaseEmpty())
        {
            SeedDataAndPersist();
        }
        else
        {
            LoadFromDatabase();
        }
    }

    private void LoadFromDatabase()
    {
        _donors.AddRange(_db.LoadAllDonors());
        _requests.AddRange(_db.LoadAllRequests());
        _responses.AddRange(_db.LoadAllResponses());

        _nextDonorId = _donors.Count > 0 ? _donors.Max(d => d.Id) + 1 : 1;
        _nextRequestId = _requests.Count > 0 ? _requests.Max(r => r.Id) + 1 : 1;
        _nextResponseId = _responses.Count > 0 ? _responses.Max(r => r.Id) + 1 : 1;
    }

    public (DonorNotificationService.RequestBroadcastResultDto? Broadcast, bool NotFound) BuildBroadcastForRequest(int requestId)
    {
        lock (_lock)
        {
            var req = _requests.FirstOrDefault(r => r.Id == requestId);
            if (req is null)
                return (null, true);

            var view = new BloodRequestViewDto(
                req.Id, req.HospitalName, req.HospitalAddress, req.ContactPhone,
                req.BloodGroup, req.NeededDonors, req.Urgency, req.Status,
                req.Latitude, req.Longitude, req.PublishedBy, req.Announcement,
                req.CreatedAt, []
            );

            var result = _notificationService.CreateBroadcastForRequest(view, _donors);
            return (result, false);
        }
    }

    public List<BloodCompatibilityService.BloodGroupSupplyItem> GetSupplyReport()
    {
        lock (_lock)
        {
            return _compatibilityService.BuildSupplyReport(_donors, _requests, _responses);
        }
    }

    public List<DonationAnalyticsService.HospitalSlaSummary> GetSlaReport()
    {
        lock (_lock)
        {
            return _analyticsService.EvaluateOpenRequestsSla(_requests, _responses);
        }
    }

    public List<DonationAnalyticsService.QuarantineRecoveryItem> GetQuarantineSchedule()
    {
        lock (_lock)
        {
            return _analyticsService.GetQuarantineRecoverySchedule(_donors);
        }
    }

    private void SeedDataAndPersist()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var now = DateTime.UtcNow;

        // 6 volunteer donors in Kyzylorda (2 with recent donations < 60 days)
        _donors.AddRange(
        [
            new Donor
            {
                Id = _nextDonorId++,
                FullName = "Айдана Нурланова",
                Address = "мкр. Акмечеть, 12",
                BloodGroup = "O-",
                Phone = "+7 (701) 452-18-90",
                LastDonationDate = today.AddDays(-95),
                IsAvailable = true
            },
            new Donor
            {
                Id = _nextDonorId++,
                FullName = "Максим Соколов",
                Address = "ул. Коркыт Ата, 45",
                BloodGroup = "A+",
                Phone = "+7 (705) 319-44-12",
                LastDonationDate = today.AddDays(-120),
                IsAvailable = true
            },
            new Donor
            {
                Id = _nextDonorId++,
                FullName = "Ерлан Касымов",
                Address = "мкр. Шугла, 24",
                BloodGroup = "B+",
                Phone = "+7 (777) 804-63-25",
                LastDonationDate = today.AddDays(-74),
                IsAvailable = true
            },
            new Donor
            {
                Id = _nextDonorId++,
                FullName = "Елена Морозова",
                Address = "пр. Абая, 31",
                BloodGroup = "O+",
                Phone = "+7 (702) 615-09-77",
                LastDonationDate = today.AddDays(-18), // Quarantine: 42 days left
                IsAvailable = true
            },
            new Donor
            {
                Id = _nextDonorId++,
                FullName = "Тимур Абдрахманов",
                Address = "ул. Муратбаева, 18",
                BloodGroup = "A-",
                Phone = "+7 (747) 290-51-38",
                LastDonationDate = today.AddDays(-88),
                IsAvailable = true
            },
            new Donor
            {
                Id = _nextDonorId++,
                FullName = "Диана Серикова",
                Address = "мкр. Мерей, 9",
                BloodGroup = "AB+",
                Phone = "+7 (708) 933-72-14",
                LastDonationDate = today.AddDays(-42), // Quarantine: 18 days left
                IsAvailable = true
            }
        ]);

        // 3 hospital requests in Kyzylorda with concise addresses, 2GIS coordinates, and doctor announcements
        _requests.AddRange(
        [
            new BloodRequest
            {
                Id = _nextRequestId++,
                HospitalName = "Многопрофильная областная больница",
                HospitalAddress = "пр. Абая Кунанбаева, 65 • приёмный покой",
                ContactPhone = "+7 (7242) 23-54-10",
                BloodGroup = "A+",
                NeededDonors = 3,
                Urgency = "Critical",
                Status = "Open",
                Latitude = 44.8392,
                Longitude = 65.5094,
                PublishedBy = "д-р Сабитов",
                Announcement = "Срочно для экстренной операции, при себе иметь удостоверение личности.",
                CreatedAt = now.AddMinutes(-35)
            },
            new BloodRequest
            {
                Id = _nextRequestId++,
                HospitalName = "Городская больница Кызылорды",
                HospitalAddress = "ул. Желтоксан, 134 • отд. трансфузиологии",
                ContactPhone = "+7 (7242) 27-18-45",
                BloodGroup = "O-",
                NeededDonors = 2,
                Urgency = "Critical",
                Status = "Open",
                Latitude = 44.8479,
                Longitude = 65.4926,
                PublishedBy = "д-р Ким",
                Announcement = "Реанимация, вход со стороны приёмного отделения.",
                CreatedAt = now.AddMinutes(-20)
            },
            new BloodRequest
            {
                Id = _nextRequestId++,
                HospitalName = "Перинатальный центр «Ана мен бала»",
                HospitalAddress = "пр. Н. Назарбаева, 16 • корпус 1",
                ContactPhone = "+7 (7242) 24-62-30",
                BloodGroup = "B+",
                NeededDonors = 2,
                Urgency = "Urgent",
                Status = "Open",
                Latitude = 44.8285,
                Longitude = 65.5180,
                PublishedBy = "д-р Алиева",
                Announcement = "",
                CreatedAt = now.AddMinutes(-55)
            }
        ]);

        // 2 active responses with status OnTheWay (concise, no visual clutter)
        _responses.AddRange(
        [
            new VolunteerResponse
            {
                Id = _nextResponseId++,
                RequestId = 1,
                DonorId = 2,
                DonorName = "Максим Соколов",
                DonorPhone = "+7 (705) 319-44-12",
                DonorBloodGroup = "A+",
                MatchType = "Exact",
                Status = "OnTheWay",
                EstimatedArrivalMinutes = 15,
                Note = "Еду на такси, паспорт с собой",
                CreatedAt = now.AddMinutes(-12)
            },
            new VolunteerResponse
            {
                Id = _nextResponseId++,
                RequestId = 2,
                DonorId = 1,
                DonorName = "Айдана Нурланова",
                DonorPhone = "+7 (701) 452-18-90",
                DonorBloodGroup = "O-",
                MatchType = "Exact",
                Status = "OnTheWay",
                EstimatedArrivalMinutes = 30,
                Note = "",
                CreatedAt = now.AddMinutes(-6)
            }
        ]);

        // Persist all initial seed entities into SQLite (Data/bloodpulse.db)
        foreach (var d in _donors) _db.InsertDonor(d);
        foreach (var r in _requests) _db.InsertRequest(r);
        foreach (var resp in _responses) _db.InsertResponse(resp);

        _nextDonorId = _donors.Max(d => d.Id) + 1;
        _nextRequestId = _requests.Max(r => r.Id) + 1;
        _nextResponseId = _responses.Max(r => r.Id) + 1;

        // Seed initial blood donation history records ("кто, когда сдал и какую кровь сдал")
        _db.InsertDonationRecord(
            donorId: 4,
            donorName: "Елена Морозова",
            donorPhone: "+7 (702) 615-09-77",
            bloodGroup: "O+",
            componentType: "Цельная кровь",
            volumeMl: 450,
            hospitalName: "Многопрофильная областная больница",
            requestId: 1,
            confirmedBy: "д-р Сабитов",
            donatedAt: now.AddDays(-18));

        _db.InsertDonationRecord(
            donorId: 6,
            donorName: "Диана Серикова",
            donorPhone: "+7 (708) 933-72-14",
            bloodGroup: "AB+",
            componentType: "Цельная кровь",
            volumeMl: 450,
            hospitalName: "Перинатальный центр «Ана мен бала»",
            requestId: 3,
            confirmedBy: "д-р Алиева",
            donatedAt: now.AddDays(-42));

        _db.InsertDonationRecord(
            donorId: 1,
            donorName: "Айдана Нурланова",
            donorPhone: "+7 (701) 452-18-90",
            bloodGroup: "O-",
            componentType: "Цельная кровь",
            volumeMl: 450,
            hospitalName: "Городская больница Кызылорды",
            requestId: 2,
            confirmedBy: "д-р Ким",
            donatedAt: now.AddDays(-95));
    }

    public DashboardStatsDto GetStats()
    {
        lock (_lock)
        {
            var today = DateOnly.FromDateTime(DateTime.Today);
            return new DashboardStatsDto(
                ActiveRequests: _requests.Count(r => r.Status == "Open"),
                CriticalRequests: _requests.Count(r => r.Status == "Open" && r.Urgency == "Critical"),
                VolunteersOnTheWay: _responses.Count(r => r.Status == "OnTheWay"),
                VolunteersArrived: _responses.Count(r => r.Status == "Arrived"),
                EligibleDonors: _donors.Count(d => BloodRules.IsDonorEligible(d, today)),
                TotalDonors: _donors.Count,
                CompletedDonations: _responses.Count(r => r.Status == "Completed")
            );
        }
    }

    public List<BloodRequestViewDto> GetAllRequestsWithResponses()
    {
        lock (_lock)
        {
            return _requests
                .OrderBy(r => r.Status == "Open" ? 0 : 1)
                .ThenBy(r => r.Urgency switch
                {
                    "Critical" => 0,
                    "Urgent" => 1,
                    _ => 2
                })
                .ThenByDescending(r => r.CreatedAt)
                .Select(r => new BloodRequestViewDto(
                    r.Id,
                    r.HospitalName,
                    r.HospitalAddress,
                    r.ContactPhone,
                    r.BloodGroup,
                    r.NeededDonors,
                    r.Urgency,
                    r.Status,
                    r.Latitude,
                    r.Longitude,
                    r.PublishedBy,
                    r.Announcement,
                    r.CreatedAt,
                    _responses
                        .Where(resp => resp.RequestId == r.Id)
                        .OrderBy(resp => resp.Status switch
                        {
                            "Arrived" => 0,
                            "OnTheWay" => 1,
                            "Completed" => 2,
                            _ => 3
                        })
                        .ThenByDescending(resp => resp.CreatedAt)
                        .ToList()
                ))
                .ToList();
        }
    }

    public (BloodRequestViewDto? Request, string? Error) CreateRequest(CreateBloodRequestDto dto, string? publishedBy = null)
    {
        if (string.IsNullOrWhiteSpace(dto.HospitalName))
            return (null, "Укажите название больницы.");
        if (string.IsNullOrWhiteSpace(dto.HospitalAddress))
            return (null, "Укажите адрес больницы.");
        if (string.IsNullOrWhiteSpace(dto.ContactPhone))
            return (null, "Укажите телефон дежурного врача.");

        var normalizedGroup = BloodRules.NormalizeBloodGroup(dto.BloodGroup);
        if (normalizedGroup is null)
            return (null, "Некорректная группа крови. Допустимы: O-, O+, A-, A+, B-, B+, AB-, AB+.");

        if (dto.NeededDonors < 1 || dto.NeededDonors > 50)
            return (null, "Количество доноров должно быть от 1 до 50.");

        var urgency = BloodRules.ValidUrgencies.FirstOrDefault(u =>
            string.Equals(u, dto.Urgency, StringComparison.OrdinalIgnoreCase));
        if (urgency is null)
            return (null, "Некорректная срочность. Допустимы: Critical, Urgent, Planned.");

        lock (_lock)
        {
            var (resolvedLat, resolvedLon) = _geoService.ResolveCoordinates(
                dto.HospitalName,
                dto.HospitalAddress,
                dto.Latitude,
                dto.Longitude,
                _nextRequestId);

            var request = new BloodRequest
            {
                Id = _nextRequestId++,
                HospitalName = dto.HospitalName.Trim(),
                HospitalAddress = dto.HospitalAddress.Trim(),
                ContactPhone = dto.ContactPhone.Trim(),
                BloodGroup = normalizedGroup,
                NeededDonors = dto.NeededDonors,
                Urgency = urgency,
                Status = "Open",
                Latitude = resolvedLat,
                Longitude = resolvedLon,
                PublishedBy = string.IsNullOrWhiteSpace(publishedBy) ? "Дежурный врач больницы" : publishedBy.Trim(),
                Announcement = string.IsNullOrWhiteSpace(dto.Announcement) ? string.Empty : dto.Announcement.Trim(),
                CreatedAt = DateTime.UtcNow
            };

            _db.InsertRequest(request);
            _nextRequestId = Math.Max(_nextRequestId, request.Id + 1);
            _requests.Add(request);

            var view = new BloodRequestViewDto(
                request.Id,
                request.HospitalName,
                request.HospitalAddress,
                request.ContactPhone,
                request.BloodGroup,
                request.NeededDonors,
                request.Urgency,
                request.Status,
                request.Latitude,
                request.Longitude,
                request.PublishedBy,
                request.Announcement,
                request.CreatedAt,
                []
            );

            return (view, null);
        }
    }

    public (List<MatchedDonorDto>? Matches, string? Error, bool NotFound) GetMatchesForRequest(int requestId)
    {
        lock (_lock)
        {
            var request = _requests.FirstOrDefault(r => r.Id == requestId);
            if (request is null)
                return (null, $"Заявка #{requestId} не найдена.", true);

            var today = DateOnly.FromDateTime(DateTime.Today);
            var activeDonorIdsForRequest = _responses
                .Where(r => r.RequestId == requestId && (r.Status == "OnTheWay" || r.Status == "Arrived"))
                .Select(r => r.DonorId)
                .ToHashSet();

            var matches = _donors
                .Where(d => BloodRules.IsDonorEligible(d, today) && !activeDonorIdsForRequest.Contains(d.Id))
                .Select(d => new
                {
                    Donor = d,
                    MatchType = BloodRules.GetCompatibility(d.BloodGroup, request.BloodGroup)
                })
                .Where(x => x.MatchType is not null)
                .OrderBy(x => x.MatchType == "Exact" ? 0 : 1)
                .ThenBy(x => x.Donor.FullName)
                .Select(x => new MatchedDonorDto(
                    x.Donor.Id,
                    x.Donor.FullName,
                    x.Donor.Address,
                    x.Donor.BloodGroup,
                    x.Donor.Phone,
                    x.Donor.LastDonationDate,
                    x.MatchType!,
                    BloodRules.DaysSinceDonation(x.Donor.LastDonationDate, today)
                ))
                .ToList();

            return (matches, null, false);
        }
    }

    public (VolunteerResponse? Response, string? Error, bool NotFound) AddVolunteerResponse(int requestId, CreateVolunteerResponseDto dto)
    {
        if (dto.EstimatedArrivalMinutes < 5 || dto.EstimatedArrivalMinutes > 360)
            return (null, "Время прибытия должно быть от 5 до 360 минут.", false);

        lock (_lock)
        {
            var request = _requests.FirstOrDefault(r => r.Id == requestId);
            if (request is null)
                return (null, $"Заявка #{requestId} не найдена.", true);

            if (request.Status != "Open" || request.NeededDonors <= 0)
                return (null, "Эта заявка уже закрыта и не требует доноров.", false);

            var donor = _donors.FirstOrDefault(d => d.Id == dto.DonorId);
            if (donor is null)
                return (null, $"Донор #{dto.DonorId} не найден.", true);

            var today = DateOnly.FromDateTime(DateTime.Today);
            if (!BloodRules.IsDonorEligible(donor, today))
            {
                var reason = BloodRules.GetEligibilityLabel(donor, today);
                return (null, $"Донор {donor.FullName} не допущен к сдаче ({reason}).", false);
            }

            var matchType = BloodRules.GetCompatibility(donor.BloodGroup, request.BloodGroup);
            if (matchType is null)
                return (null, $"Группа крови донора ({donor.BloodGroup}) не совместима с требуемой ({request.BloodGroup}).", false);

            var alreadyActive = _responses.Any(r =>
                r.RequestId == requestId &&
                r.DonorId == donor.Id &&
                (r.Status == "OnTheWay" || r.Status == "Arrived"));

            if (alreadyActive)
                return (null, $"Донор {donor.FullName} уже откликнулся на эту заявку.", false);

            var response = new VolunteerResponse
            {
                Id = _nextResponseId++,
                RequestId = request.Id,
                DonorId = donor.Id,
                DonorName = donor.FullName,
                DonorPhone = donor.Phone,
                DonorBloodGroup = donor.BloodGroup,
                MatchType = matchType,
                Status = "OnTheWay",
                EstimatedArrivalMinutes = dto.EstimatedArrivalMinutes,
                Note = string.IsNullOrWhiteSpace(dto.Note) ? string.Empty : dto.Note.Trim(),
                CreatedAt = DateTime.UtcNow
            };

            _db.InsertResponse(response);
            _nextResponseId = Math.Max(_nextResponseId, response.Id + 1);
            _responses.Add(response);
            return (response, null, false);
        }
    }

    public (object? Result, string? Error, bool NotFound) UpdateResponseStatus(
        int responseId,
        UpdateResponseStatusDto dto,
        string? confirmedBy = null)
    {
        var newStatus = BloodRules.ValidResponseStatuses.FirstOrDefault(s =>
            string.Equals(s, dto.Status, StringComparison.OrdinalIgnoreCase));

        if (newStatus is null || newStatus == "OnTheWay")
            return (null, "Допустимые статусы обновления: Arrived, Completed, Cancelled.", false);

        lock (_lock)
        {
            var response = _responses.FirstOrDefault(r => r.Id == responseId);
            if (response is null)
                return (null, $"Отклик #{responseId} не найден.", true);

            if (response.Status is "Completed" or "Cancelled")
                return (null, $"Нельзя изменить статус уже завершённого отклика ({response.Status}).", false);

            var request = _requests.FirstOrDefault(r => r.Id == response.RequestId);
            if (request is null)
                return (null, "Связанная заявка не найдена.", true);

            var donor = _donors.FirstOrDefault(d => d.Id == response.DonorId);
            SqliteDatabaseService.DonationHistoryRecord? donationRecord = null;

            if (newStatus == "Arrived")
            {
                response.Status = "Arrived";
                _db.UpdateResponseStatus(response.Id, response.Status);
            }
            else if (newStatus == "Completed")
            {
                response.Status = "Completed";
                _db.UpdateResponseStatus(response.Id, response.Status);

                if (request.NeededDonors > 0)
                    request.NeededDonors--;

                if (request.NeededDonors == 0)
                    request.Status = "Fulfilled";

                _db.UpdateRequestProgress(request.Id, request.NeededDonors, request.Status);

                var today = DateOnly.FromDateTime(DateTime.Today);
                if (donor is not null)
                {
                    donor.LastDonationDate = today;
                    _db.UpdateDonorLastDonationDate(donor.Id, today);
                }

                // Permanently record in SQLite WHEN and WHAT BLOOD was donated!
                donationRecord = _db.InsertDonationRecord(
                    donorId: response.DonorId,
                    donorName: response.DonorName,
                    donorPhone: response.DonorPhone,
                    bloodGroup: response.DonorBloodGroup,
                    componentType: "Цельная кровь",
                    volumeMl: 450,
                    hospitalName: request.HospitalName,
                    requestId: request.Id,
                    confirmedBy: string.IsNullOrWhiteSpace(confirmedBy) ? "Дежурный врач" : confirmedBy.Trim(),
                    donatedAt: DateTime.UtcNow
                );
            }
            else if (newStatus == "Cancelled")
            {
                response.Status = "Cancelled";
                _db.UpdateResponseStatus(response.Id, response.Status);
            }

            return (new
            {
                response,
                requestStatus = request.Status,
                neededDonors = request.NeededDonors,
                donationRecord
            }, null, false);
        }
    }

    public List<DonorViewDto> GetAllDonors()
    {
        lock (_lock)
        {
            var today = DateOnly.FromDateTime(DateTime.Today);
            return _donors
                .OrderByDescending(d => BloodRules.IsDonorEligible(d, today))
                .ThenBy(d => d.FullName)
                .Select(d => ToDonorView(d, today))
                .ToList();
        }
    }

    public (DonorViewDto? Donor, string? Error) CreateDonor(CreateDonorDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.FullName))
            return (null, "Укажите ФИО волонтёра-донора.");

        var normalizedGroup = BloodRules.NormalizeBloodGroup(dto.BloodGroup);
        if (normalizedGroup is null)
            return (null, "Некорректная группа крови. Допустимы: O-, O+, A-, A+, B-, B+, AB-, AB+.");

        if (string.IsNullOrWhiteSpace(dto.Phone))
            return (null, "Укажите контактный телефон донора.");

        var today = DateOnly.FromDateTime(DateTime.Today);
        var lastDonation = dto.LastDonationDate ?? today.AddDays(-90);
        if (lastDonation > today)
            return (null, "Дата последней донации не может быть в будущем.");

        lock (_lock)
        {
            var donor = new Donor
            {
                Id = _nextDonorId++,
                FullName = dto.FullName.Trim(),
                Address = string.IsNullOrWhiteSpace(dto.Address) ? "г. Кызылорда" : dto.Address.Trim(),
                BloodGroup = normalizedGroup,
                Phone = dto.Phone.Trim(),
                LastDonationDate = lastDonation,
                IsAvailable = dto.IsAvailable ?? true
            };

            _db.InsertDonor(donor);
            _nextDonorId = Math.Max(_nextDonorId, donor.Id + 1);
            _donors.Add(donor);
            return (ToDonorView(donor, today), null);
        }
    }

    private static DonorViewDto ToDonorView(Donor d, DateOnly today)
    {
        var daysSince = BloodRules.DaysSinceDonation(d.LastDonationDate, today);
        var daysUntil = BloodRules.DaysUntilEligible(d, today);
        var isEligible = BloodRules.IsDonorEligible(d, today);
        var label = BloodRules.GetEligibilityLabel(d, today);

        return new DonorViewDto(
            d.Id,
            d.FullName,
            d.Address,
            d.BloodGroup,
            d.Phone,
            d.LastDonationDate,
            d.IsAvailable,
            isEligible,
            daysSince,
            daysUntil,
            label
        );
    }
}

// ============================================================
// Auth Service (Phone + Password Login & Volunteer Registration)
// ============================================================

public sealed class AuthService
{
    private const string DemoPhone = "+77771234567";
    private const string DemoVolunteerPassword = "demo";
    private const string DemoHospitalPassword = "#doctor";

    private sealed record RegisteredAccount(
        string Phone,
        string Password,
        string FullName,
        string Address,
        string BloodGroup,
        int DonorId
    );

    private readonly object _lock = new();
    private readonly SqliteDatabaseService _db;
    private readonly Dictionary<string, AuthSessionDto> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RegisteredAccount> _accounts = new(StringComparer.Ordinal);

    public AuthService(SqliteDatabaseService db)
    {
        _db = db;
        foreach (var stored in _db.LoadAllUserAccounts())
        {
            _accounts[stored.Phone] = new RegisteredAccount(
                stored.Phone,
                stored.Password,
                stored.FullName,
                stored.Address,
                stored.BloodGroup,
                stored.DonorId);
        }
    }

    public (AuthSessionDto? Session, string? Error) RegisterVolunteer(RegisterVolunteerDto dto, BloodPulseStore store)
    {
        if (string.IsNullOrWhiteSpace(dto.FullName))
            return (null, "Укажите ФИО.");
        if (string.IsNullOrWhiteSpace(dto.Address))
            return (null, "Укажите адрес проживания.");

        var normalizedGroup = BloodRules.NormalizeBloodGroup(dto.BloodGroup);
        if (normalizedGroup is null)
            return (null, "Выберите корректную группу крови.");

        var normalizedPhone = NormalizePhone(dto.Phone);
        if (string.IsNullOrWhiteSpace(normalizedPhone) || normalizedPhone.Length < 10)
            return (null, "Укажите корректный номер телефона.");

        var password = dto.Password?.Trim() ?? string.Empty;
        if (password.Length < 3)
            return (null, "Пароль должен содержать минимум 3 символа.");

        lock (_lock)
        {
            if (_accounts.ContainsKey(normalizedPhone))
                return (null, "Этот номер уже зарегистрирован. Перейдите на вкладку «Вход».");
        }

        var (createdDonor, donorError) = store.CreateDonor(new CreateDonorDto(
            FullName: dto.FullName.Trim(),
            BloodGroup: normalizedGroup,
            Phone: normalizedPhone,
            LastDonationDate: null,
            IsAvailable: true,
            Address: dto.Address.Trim()
        ));

        if (donorError is not null || createdDonor is null)
            return (null, donorError ?? "Не удалось зарегистрировать донора.");

        var token = Guid.NewGuid().ToString("N");
        var session = new AuthSessionDto(
            Token: token,
            Phone: normalizedPhone,
            Role: "volunteer",
            DisplayName: createdDonor.FullName,
            DonorId: createdDonor.Id,
            BloodGroup: createdDonor.BloodGroup,
            Address: createdDonor.Address
        );

        var accountRecord = new RegisteredAccount(
            Phone: normalizedPhone,
            Password: password,
            FullName: createdDonor.FullName,
            Address: createdDonor.Address,
            BloodGroup: createdDonor.BloodGroup,
            DonorId: createdDonor.Id
        );

        _db.UpsertUserAccount(new SqliteDatabaseService.StoredUserAccount(
            accountRecord.Phone,
            accountRecord.Password,
            accountRecord.FullName,
            accountRecord.Address,
            accountRecord.BloodGroup,
            accountRecord.DonorId
        ));

        lock (_lock)
        {
            _accounts[normalizedPhone] = accountRecord;
            _sessions[token] = session;
        }

        return (session, null);
    }

    public (AuthSessionDto? Session, string? Error) Login(LoginRequestDto dto)
    {
        var normalizedPhone = NormalizePhone(dto.Phone);
        var password = dto.Password?.Trim() ?? string.Empty;

        // 1. Check demo hospital doctor account (+77771234567 / #doctor)
        if (normalizedPhone == DemoPhone && password == DemoHospitalPassword)
        {
            var doctorName = string.IsNullOrWhiteSpace(dto.DisplayName)
                ? "Дежурный врач (Кызылорда)"
                : dto.DisplayName.Trim();
            return IssueSession(normalizedPhone, "hospital", doctorName, null, null, null);
        }

        // 2. Check registered volunteer accounts
        RegisteredAccount? registered = null;
        lock (_lock)
        {
            _accounts.TryGetValue(normalizedPhone, out registered);
        }

        if (registered is not null)
        {
            if (registered.Password != password)
                return (null, "Неверный пароль.");

            return IssueSession(
                registered.Phone,
                "volunteer",
                registered.FullName,
                registered.DonorId,
                registered.BloodGroup,
                registered.Address);
        }

        // 3. Check demo volunteer account (+77771234567 / demo)
        if (normalizedPhone == DemoPhone && password == DemoVolunteerPassword)
        {
            var volName = string.IsNullOrWhiteSpace(dto.DisplayName)
                ? "Айдана Нурланова"
                : dto.DisplayName.Trim();
            return IssueSession(normalizedPhone, "volunteer", volName, 1, "O-", "мкр. Акмечеть, 12");
        }

        return (null, "Аккаунт не найден или неверный пароль. Зарегистрируйтесь или используйте демо-вход.");
    }

    private (AuthSessionDto? Session, string? Error) IssueSession(
        string phone,
        string role,
        string displayName,
        int? donorId,
        string? bloodGroup,
        string? address)
    {
        var token = Guid.NewGuid().ToString("N");
        var session = new AuthSessionDto(token, phone, role, displayName, donorId, bloodGroup, address);
        lock (_lock)
        {
            _sessions[token] = session;
        }
        return (session, null);
    }

    public AuthSessionDto? GetSessionFromRequest(HttpContext ctx)
    {
        var token = ExtractBearerToken(ctx);
        if (token is null)
            return null;

        lock (_lock)
        {
            return _sessions.TryGetValue(token, out var session) ? session : null;
        }
    }

    public void Logout(HttpContext ctx)
    {
        var token = ExtractBearerToken(ctx);
        if (token is null)
            return;

        lock (_lock)
        {
            _sessions.Remove(token);
        }
    }

    private static string? ExtractBearerToken(HttpContext ctx)
    {
        var header = ctx.Request.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;

        return header["Bearer ".Length..].Trim();
    }

    private static string NormalizePhone(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var digits = new string(raw.Where(char.IsDigit).ToArray());
        if (digits.Length == 11 && digits.StartsWith('8'))
            digits = "7" + digits[1..];
        if (digits.Length == 10)
            digits = "7" + digits;

        return digits.Length == 11 ? "+" + digits : raw.Trim();
    }
}
