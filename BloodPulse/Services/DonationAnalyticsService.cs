namespace BloodPulse.Services;

/// <summary>
/// Clinical SLA response-time evaluator and donor quarantine recovery scheduler.
/// </summary>
public sealed class DonationAnalyticsService
{
    public sealed record QuarantineRecoveryItem(
        int DonorId,
        string FullName,
        string BloodGroup,
        string Phone,
        DateOnly LastDonationDate,
        DateOnly EligibleFromDate,
        int DaysRemaining
    );

    public sealed record HospitalSlaSummary(
        int RequestId,
        string HospitalName,
        string BloodGroup,
        string Urgency,
        int TargetArrivalMinutes,
        int? FastestVolunteerMinutes,
        int ActiveRespondersCount,
        bool IsMeetingSla,
        string SlaStatusLabel
    );

    /// <summary>
    /// Builds a chronological recovery calendar of donors currently in their 60-day post-donation quarantine.
    /// </summary>
    public List<QuarantineRecoveryItem> GetQuarantineRecoverySchedule(
        IReadOnlyCollection<Donor> donors,
        DateOnly? referenceDate = null)
    {
        var today = referenceDate ?? DateOnly.FromDateTime(DateTime.Today);

        return donors
            .Where(d => d.IsAvailable && !BloodRules.IsDonorEligible(d, today))
            .Select(d =>
            {
                int remaining = BloodRules.DaysUntilEligible(d, today);
                var unlockDate = today.AddDays(remaining);
                return new QuarantineRecoveryItem(
                    DonorId: d.Id,
                    FullName: d.FullName,
                    BloodGroup: d.BloodGroup,
                    Phone: d.Phone,
                    LastDonationDate: d.LastDonationDate,
                    EligibleFromDate: unlockDate,
                    DaysRemaining: remaining
                );
            })
            .OrderBy(item => item.DaysRemaining)
            .ThenBy(item => item.FullName)
            .ToList();
    }

    /// <summary>
    /// Evaluates active hospital blood requests against emergency MedTech SLA arrival targets:
    /// Critical = 30 min, Urgent = 60 min, Planned = 180 min.
    /// </summary>
    public List<HospitalSlaSummary> EvaluateOpenRequestsSla(
        IReadOnlyCollection<BloodRequest> requests,
        IReadOnlyCollection<VolunteerResponse> responses)
    {
        var openRequests = requests
            .Where(r => r.Status == "Open")
            .OrderBy(r => r.Urgency == "Critical" ? 0 : r.Urgency == "Urgent" ? 1 : 2)
            .ToList();

        var summaries = new List<HospitalSlaSummary>(openRequests.Count);

        foreach (var req in openRequests)
        {
            int targetMinutes = req.Urgency switch
            {
                "Critical" => 30,
                "Urgent" => 60,
                _ => 180
            };

            var activeForReq = responses
                .Where(resp => resp.RequestId == req.Id && resp.Status is "OnTheWay" or "Arrived")
                .ToList();

            bool anyArrived = activeForReq.Any(r => r.Status == "Arrived");
            int? fastestEta = anyArrived
                ? 0
                : activeForReq.Count > 0
                    ? activeForReq.Min(r => r.EstimatedArrivalMinutes)
                    : null;

            bool meetingSla = fastestEta.HasValue && fastestEta.Value <= targetMinutes;

            string statusLabel = anyArrived
                ? "Волонтёр уже в приёмном покое"
                : !fastestEta.HasValue
                    ? "Ожидается отклик волонтёров"
                    : meetingSla
                        ? $"В рамках SLA (~{fastestEta.Value} мин ≤ {targetMinutes} мин)"
                        : $"Превышение целевого SLA (~{fastestEta.Value} мин > {targetMinutes} мин)";

            summaries.Add(new HospitalSlaSummary(
                RequestId: req.Id,
                HospitalName: req.HospitalName,
                BloodGroup: req.BloodGroup,
                Urgency: req.Urgency,
                TargetArrivalMinutes: targetMinutes,
                FastestVolunteerMinutes: fastestEta,
                ActiveRespondersCount: activeForReq.Count,
                IsMeetingSla: meetingSla,
                SlaStatusLabel: statusLabel
            ));
        }

        return summaries;
    }
}
