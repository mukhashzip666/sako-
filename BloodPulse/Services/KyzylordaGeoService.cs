namespace BloodPulse.Services;

/// <summary>
/// Directory of Kyzylorda medical institutions, automatic 2GIS coordinate resolver,
/// and Haversine travel distance / ETA calculator for Kyzylorda city.
/// </summary>
public sealed class KyzylordaGeoService
{
    public const double CityCenterLatitude = 44.8428;
    public const double CityCenterLongitude = 65.5025;
    private const double EarthRadiusKm = 6371.0;
    private const double AverageCitySpeedKmh = 34.0;

    public sealed record KyzylordaHospitalEntry(
        string Code,
        string OfficialName,
        string ShortAddress,
        string District,
        string DefaultPhone,
        double Latitude,
        double Longitude,
        string[] Keywords
    );

    public sealed record TravelEstimateDto(
        double DistanceKm,
        int EstimatedDriveMinutes,
        string TwoGisRouteUrl
    );

    private static readonly List<KyzylordaHospitalEntry> KnownHospitals =
    [
        new(
            Code: "KYZ-MOB",
            OfficialName: "Многопрофильная областная больница",
            ShortAddress: "пр. Абая Кунанбаева, 65 • приёмный покой",
            District: "Центральный район",
            DefaultPhone: "+7 (7242) 23-54-10",
            Latitude: 44.8392,
            Longitude: 65.5094,
            Keywords: ["областная", "моб", "омц", "абая"]
        ),
        new(
            Code: "KYZ-CITY",
            OfficialName: "Городская больница Кызылорды",
            ShortAddress: "ул. Желтоксан, 134 • отд. трансфузиологии",
            District: "Желтоксан",
            DefaultPhone: "+7 (7242) 27-18-45",
            Latitude: 44.8479,
            Longitude: 65.4926,
            Keywords: ["городская", "гкб", "желтоксан"]
        ),
        new(
            Code: "KYZ-PERI",
            OfficialName: "Перинатальный центр «Ана мен бала»",
            ShortAddress: "пр. Н. Назарбаева, 16 • корпус 1",
            District: "Юго-Восток",
            DefaultPhone: "+7 (7242) 24-62-30",
            Latitude: 44.8285,
            Longitude: 65.5180,
            Keywords: ["перинатальный", "ана мен бала", "роддом", "назарбаева"]
        ),
        new(
            Code: "KYZ-BLOOD",
            OfficialName: "Областной центр крови г. Кызылорда",
            ShortAddress: "ул. Коркыт Ата, 73 • донорский зал",
            District: "Коркыт Ата",
            DefaultPhone: "+7 (7242) 23-91-02",
            Latitude: 44.8446,
            Longitude: 65.5041,
            Keywords: ["центр крови", "оцк", "коркыт"]
        ),
        new(
            Code: "KYZ-CHILD",
            OfficialName: "Многопрофильная областная детская больница",
            ShortAddress: "пр. Н. Назарбаева, 14 • экстренный блок",
            District: "Юго-Восток",
            DefaultPhone: "+7 (7242) 24-58-19",
            Latitude: 44.8304,
            Longitude: 65.5152,
            Keywords: ["детская", "одб"]
        ),
        new(
            Code: "KYZ-RAIL",
            OfficialName: "Казалинская / Кызылординская ЖД больница",
            ShortAddress: "ул. Ауэзова, 18 • хирургический корпус",
            District: "Привокзальный район",
            DefaultPhone: "+7 (7242) 26-14-80",
            Latitude: 44.8552,
            Longitude: 65.4871,
            Keywords: ["жд", "железнодорожная", "ауэзова", "вокзал"]
        )
    ];

    public IReadOnlyList<KyzylordaHospitalEntry> GetCatalog() => KnownHospitals;

    /// <summary>
    /// Resolves Kyzylorda 2GIS coordinates by matching hospital name or street keywords,
    /// falling back to deterministic coordinates inside central Kyzylorda.
    /// </summary>
    public (double Latitude, double Longitude) ResolveCoordinates(
        string hospitalName,
        string hospitalAddress,
        double? explicitLat,
        double? explicitLon,
        int sequenceSeed)
    {
        if (explicitLat.HasValue && explicitLon.HasValue &&
            explicitLat.Value is >= 43.0 and <= 46.5 &&
            explicitLon.Value is >= 63.0 and <= 68.0)
        {
            return (explicitLat.Value, explicitLon.Value);
        }

        var combined = $"{hospitalName} {hospitalAddress}".ToLowerInvariant();
        foreach (var entry in KnownHospitals)
        {
            if (entry.Keywords.Any(k => combined.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                return (entry.Latitude, entry.Longitude);
            }
        }

        double latOffset = ((sequenceSeed % 7) - 3) * 0.0038;
        double lonOffset = (((sequenceSeed * 3) % 7) - 3) * 0.0045;

        return (
            Math.Round(CityCenterLatitude + latOffset, 5),
            Math.Round(CityCenterLongitude + lonOffset, 5)
        );
    }

    /// <summary>
    /// Computes great-circle distance in kilometers and urban travel ETA in Kyzylorda.
    /// </summary>
    public TravelEstimateDto EstimateFromCityCenter(double targetLat, double targetLon)
    {
        double distanceKm = CalculateHaversineKm(
            CityCenterLatitude,
            CityCenterLongitude,
            targetLat,
            targetLon);

        int driveMinutes = Math.Max(5, (int)Math.Ceiling((distanceKm / AverageCitySpeedKmh) * 60.0) + 4);
        string routeUrl = $"https://2gis.kz/kyzylorda/geo/{targetLon:F5},{targetLat:F5}";

        return new TravelEstimateDto(
            DistanceKm: Math.Round(distanceKm, 2),
            EstimatedDriveMinutes: driveMinutes,
            TwoGisRouteUrl: routeUrl
        );
    }

    public static double CalculateHaversineKm(double lat1, double lon1, double lat2, double lon2)
    {
        double dLat = DegreesToRadians(lat2 - lat1);
        double dLon = DegreesToRadians(lon2 - lon1);

        double rLat1 = DegreesToRadians(lat1);
        double rLat2 = DegreesToRadians(lat2);

        double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                   Math.Cos(rLat1) * Math.Cos(rLat2) *
                   Math.Sin(dLon / 2) * Math.Sin(dLon / 2);

        double c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        return EarthRadiusKm * c;
    }

    private static double DegreesToRadians(double degrees) => degrees * (Math.PI / 180.0);
}
