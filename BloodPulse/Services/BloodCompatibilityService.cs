namespace BloodPulse.Services;

/// <summary>
/// Clinical blood compatibility, donor priority scoring, and regional blood-group deficit analyzer.
/// </summary>
public sealed class BloodCompatibilityService
{
    public sealed record BloodGroupSupplyItem(
        string BloodGroup,
        int TotalDonors,
        int EligibleDonors,
        int QuarantinedDonors,
        int OpenDemandUnits,
        int ActiveResponders,
        string DeficitLevel,
        string ClinicalRecommendation
    );

    public sealed record PriorityMatchResult(
        int DonorId,
        string FullName,
        string BloodGroup,
        string MatchType,
        int PriorityScore,
        string PriorityTier,
        string ClinicalRationale
    );

    /// <summary>
    /// Computes clinical priority score (0..100) for a compatible & eligible donor
    /// factoring ABO/Rh exactness, O- universal reserve conservation, recovery window, and request urgency.
    /// </summary>
    public PriorityMatchResult EvaluateCandidatePriority(
        Donor donor,
        BloodRequest request,
        DateOnly referenceDate)
    {
        var matchType = BloodRules.GetCompatibility(donor.BloodGroup, request.BloodGroup) ?? "Incompatible";
        var daysSince = BloodRules.DaysSinceDonation(donor.LastDonationDate, referenceDate);

        int score = matchType == "Exact" ? 70 : 48;

        // Conserve O- universal erythrocyte reserve when recipient is not O- and request is not Critical
        bool isUniversalDonorForOtherGroup =
            string.Equals(donor.BloodGroup, "O-", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(request.BloodGroup, "O-", StringComparison.OrdinalIgnoreCase);

        if (isUniversalDonorForOtherGroup && !string.Equals(request.Urgency, "Critical", StringComparison.OrdinalIgnoreCase))
        {
            score -= 12;
        }

        // Recovery bonus beyond minimum 60-day quarantine (up to +20 pts)
        int extraRecoveryDays = Math.Max(0, daysSince - BloodRules.MinimumDaysBetweenDonations);
        score += Math.Min(20, extraRecoveryDays / 6);

        // Urgency boost
        score += request.Urgency switch
        {
            "Critical" => 10,
            "Urgent" => 5,
            _ => 0
        };

        score = Math.Clamp(score, 1, 100);

        string tier = score switch
        {
            >= 80 => "Primary",
            >= 60 => "Recommended",
            _ => "Reserve"
        };

        string rationale = matchType == "Exact"
            ? $"Точное совпадение ({donor.BloodGroup}), восстановление {daysSince} дн."
            : isUniversalDonorForOtherGroup
                ? $"Универсальный резерв (O- → {request.BloodGroup}), восстановление {daysSince} дн."
                : $"Совместимая группа ({donor.BloodGroup} → {request.BloodGroup}), восстановление {daysSince} дн.";

        return new PriorityMatchResult(
            donor.Id,
            donor.FullName,
            donor.BloodGroup,
            matchType,
            score,
            tier,
            rationale
        );
    }

    /// <summary>
    /// Builds a real-time supply vs. hospital demand balance sheet across all 8 ABO/Rh blood groups.
    /// </summary>
    public List<BloodGroupSupplyItem> BuildSupplyReport(
        IReadOnlyCollection<Donor> donors,
        IReadOnlyCollection<BloodRequest> requests,
        IReadOnlyCollection<VolunteerResponse> responses,
        DateOnly? referenceDate = null)
    {
        var today = referenceDate ?? DateOnly.FromDateTime(DateTime.Today);
        var openRequests = requests.Where(r => r.Status == "Open").ToList();
        var activeResponses = responses
            .Where(r => r.Status is "OnTheWay" or "Arrived")
            .ToList();

        var report = new List<BloodGroupSupplyItem>(BloodRules.ValidBloodGroups.Length);

        foreach (var group in BloodRules.ValidBloodGroups)
        {
            var groupDonors = donors
                .Where(d => string.Equals(d.BloodGroup, group, StringComparison.OrdinalIgnoreCase))
                .ToList();

            int total = groupDonors.Count;
            int eligible = groupDonors.Count(d => BloodRules.IsDonorEligible(d, today));
            int quarantined = total - eligible;

            int demand = openRequests
                .Where(r => string.Equals(r.BloodGroup, group, StringComparison.OrdinalIgnoreCase))
                .Sum(r => r.NeededDonors);

            int responding = activeResponses
                .Count(r => string.Equals(r.DonorBloodGroup, group, StringComparison.OrdinalIgnoreCase));

            string deficitLevel;
            string recommendation;

            if (demand > eligible)
            {
                deficitLevel = "CriticalDeficit";
                recommendation = $"Дефицит группы {group}: требуется привлечение совместимых доноров (O-).";
            }
            else if (eligible <= 1 && demand > 0)
            {
                deficitLevel = "LowReserve";
                recommendation = $"Низкий резерв {group}: рекомендуется уведомить резервных волонтёров.";
            }
            else if (eligible == 0)
            {
                deficitLevel = "Watch";
                recommendation = $"Нет готовых доноров {group} вне карантина.";
            }
            else
            {
                deficitLevel = "Optimal";
                recommendation = $"Достаточный пул готовых доноров группы {group}.";
            }

            report.Add(new BloodGroupSupplyItem(
                BloodGroup: group,
                TotalDonors: total,
                EligibleDonors: eligible,
                QuarantinedDonors: quarantined,
                OpenDemandUnits: demand,
                ActiveResponders: responding,
                DeficitLevel: deficitLevel,
                ClinicalRecommendation: recommendation
            ));
        }

        return report;
    }
}
