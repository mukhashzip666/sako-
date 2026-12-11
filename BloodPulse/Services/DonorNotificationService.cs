namespace BloodPulse.Services;

/// <summary>
/// Builds targeted donor notifications and WhatsApp dispatch links whenever a hospital
/// publishes a blood request, matching registered donors in the database by blood group and eligibility.
/// </summary>
public sealed class DonorNotificationService
{
    public sealed record NotifiedDonorRecipientDto(
        int DonorId,
        string FullName,
        string BloodGroup,
        string Address,
        string Phone,
        string MatchType,
        string MessageText,
        string WhatsAppUrl
    );

    public sealed record RequestBroadcastResultDto(
        int RequestId,
        string HospitalName,
        string RequiredBloodGroup,
        int TotalMatchedInDatabase,
        string BroadcastTemplate,
        List<NotifiedDonorRecipientDto> Recipients
    );

    public sealed record VolunteerInboxAlertDto(
        int Id,
        int DonorId,
        int RequestId,
        string HospitalName,
        string HospitalAddress,
        string RequiredBloodGroup,
        string Urgency,
        string MessageText,
        DateTime CreatedAtUtc
    );

    private readonly object _lock = new();
    private readonly List<VolunteerInboxAlertDto> _alerts = [];
    private int _nextAlertId = 1;

    /// <summary>
    /// Finds all eligible & compatible donors in the database for a newly published request,
    /// stores in-app inbox alerts for them, and returns ready-to-send WhatsApp deep links.
    /// </summary>
    public RequestBroadcastResultDto CreateBroadcastForRequest(
        BloodRequestViewDto request,
        IReadOnlyCollection<Donor> allDonors,
        DateOnly? referenceDate = null)
    {
        var today = referenceDate ?? DateOnly.FromDateTime(DateTime.Today);

        string urgencyWord = request.Urgency switch
        {
            "Critical" => "ЭКСТРЕННО",
            "Urgent" => "Срочно",
            _ => "Планово"
        };

        string extraNote = string.IsNullOrWhiteSpace(request.Announcement)
            ? string.Empty
            : $" ({request.Announcement})";

        string template =
            $"{urgencyWord}: в «{request.HospitalName}» ({request.HospitalAddress}) нужна донорская кровь группы {request.BloodGroup}{extraNote}. " +
            $"Врач: {request.ContactPhone}. Откликнитесь в BloodPulse.";

        var matchedRecipients = new List<NotifiedDonorRecipientDto>();

        foreach (var donor in allDonors)
        {
            if (!BloodRules.IsDonorEligible(donor, today))
                continue;

            var matchType = BloodRules.GetCompatibility(donor.BloodGroup, request.BloodGroup);
            if (matchType is null)
                continue;

            string personalMessage =
                $"Здравствуйте, {donor.FullName}! Вы зарегистрированы в базе доноров BloodPulse (группа {donor.BloodGroup}). " +
                template;

            string digits = new string(donor.Phone.Where(char.IsDigit).ToArray());
            if (digits.Length == 11 && digits.StartsWith('8'))
                digits = "7" + digits[1..];
            else if (digits.Length == 10)
                digits = "7" + digits;

            string encodedMsg = Uri.EscapeDataString(personalMessage);
            string waUrl = string.IsNullOrEmpty(digits)
                ? $"https://wa.me/?text={encodedMsg}"
                : $"https://wa.me/{digits}?text={encodedMsg}";

            matchedRecipients.Add(new NotifiedDonorRecipientDto(
                DonorId: donor.Id,
                FullName: donor.FullName,
                BloodGroup: donor.BloodGroup,
                Address: donor.Address,
                Phone: donor.Phone,
                MatchType: matchType,
                MessageText: personalMessage,
                WhatsAppUrl: waUrl
            ));
        }

        var ordered = matchedRecipients
            .OrderBy(r => r.MatchType == "Exact" ? 0 : 1)
            .ThenBy(r => r.FullName)
            .ToList();

        lock (_lock)
        {
            foreach (var rec in ordered)
            {
                _alerts.Insert(0, new VolunteerInboxAlertDto(
                    Id: _nextAlertId++,
                    DonorId: rec.DonorId,
                    RequestId: request.Id,
                    HospitalName: request.HospitalName,
                    HospitalAddress: request.HospitalAddress,
                    RequiredBloodGroup: request.BloodGroup,
                    Urgency: request.Urgency,
                    MessageText: rec.MessageText,
                    CreatedAtUtc: DateTime.UtcNow
                ));
            }
        }

        return new RequestBroadcastResultDto(
            RequestId: request.Id,
            HospitalName: request.HospitalName,
            RequiredBloodGroup: request.BloodGroup,
            TotalMatchedInDatabase: ordered.Count,
            BroadcastTemplate: template,
            Recipients: ordered
        );
    }

    public List<VolunteerInboxAlertDto> GetAlertsForDonor(int donorId)
    {
        lock (_lock)
        {
            return _alerts
                .Where(a => a.DonorId == donorId)
                .Take(10)
                .ToList();
        }
    }
}
