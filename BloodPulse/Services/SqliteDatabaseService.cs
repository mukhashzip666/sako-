using System.Globalization;
using Microsoft.Data.Sqlite;

namespace BloodPulse.Services;

/// <summary>
/// Persistent SQLite storage engine (Data/bloodpulse.db) for donors, registered user accounts,
/// hospital blood requests, live volunteer responses, and permanent blood donation history.
/// </summary>
public sealed class SqliteDatabaseService
{
    public sealed record DonationHistoryRecord(
        int Id,
        int DonorId,
        string DonorName,
        string DonorPhone,
        string BloodGroup,
        string ComponentType,
        int VolumeMl,
        string HospitalName,
        int? RequestId,
        string ConfirmedBy,
        DateTime DonatedAt
    );

    public sealed record StoredUserAccount(
        string Phone,
        string Password,
        string FullName,
        string Address,
        string BloodGroup,
        int DonorId
    );

    private readonly string _connectionString;
    public string DatabaseFilePath { get; }

    public SqliteDatabaseService(IWebHostEnvironment env)
    {
        var dataDir = Path.Combine(env.ContentRootPath, "Data");
        Directory.CreateDirectory(dataDir);
        DatabaseFilePath = Path.Combine(dataDir, "bloodpulse.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabaseFilePath,
            ForeignKeys = true
        }.ToString();

        InitializeSchema();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private void InitializeSchema()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Donors (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                FullName TEXT NOT NULL,
                Address TEXT NOT NULL,
                BloodGroup TEXT NOT NULL,
                Phone TEXT NOT NULL,
                LastDonationDate TEXT NOT NULL,
                IsAvailable INTEGER NOT NULL DEFAULT 1
            );

            CREATE TABLE IF NOT EXISTS UserAccounts (
                Phone TEXT PRIMARY KEY,
                Password TEXT NOT NULL,
                FullName TEXT NOT NULL,
                Address TEXT NOT NULL,
                BloodGroup TEXT NOT NULL,
                DonorId INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS BloodRequests (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                HospitalName TEXT NOT NULL,
                HospitalAddress TEXT NOT NULL,
                ContactPhone TEXT NOT NULL,
                BloodGroup TEXT NOT NULL,
                NeededDonors INTEGER NOT NULL,
                Urgency TEXT NOT NULL,
                Status TEXT NOT NULL,
                Latitude REAL NOT NULL,
                Longitude REAL NOT NULL,
                PublishedBy TEXT NOT NULL,
                Announcement TEXT NOT NULL,
                CreatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS VolunteerResponses (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                RequestId INTEGER NOT NULL,
                DonorId INTEGER NOT NULL,
                DonorName TEXT NOT NULL,
                DonorPhone TEXT NOT NULL,
                DonorBloodGroup TEXT NOT NULL,
                MatchType TEXT NOT NULL,
                Status TEXT NOT NULL,
                EstimatedArrivalMinutes INTEGER NOT NULL,
                Note TEXT NOT NULL,
                CreatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS DonationHistory (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                DonorId INTEGER NOT NULL,
                DonorName TEXT NOT NULL,
                DonorPhone TEXT NOT NULL,
                BloodGroup TEXT NOT NULL,
                ComponentType TEXT NOT NULL,
                VolumeMl INTEGER NOT NULL,
                HospitalName TEXT NOT NULL,
                RequestId INTEGER NULL,
                ConfirmedBy TEXT NOT NULL,
                DonatedAt TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public bool IsDatabaseEmpty()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM Donors;";
        var count = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        return count == 0;
    }

    // --- Donors ---
    public List<Donor> LoadAllDonors()
    {
        var list = new List<Donor>();
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, FullName, Address, BloodGroup, Phone, LastDonationDate, IsAvailable FROM Donors ORDER BY Id;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new Donor
            {
                Id = reader.GetInt32(0),
                FullName = reader.GetString(1),
                Address = reader.GetString(2),
                BloodGroup = reader.GetString(3),
                Phone = reader.GetString(4),
                LastDonationDate = DateOnly.Parse(reader.GetString(5), CultureInfo.InvariantCulture),
                IsAvailable = reader.GetInt32(6) != 0
            });
        }
        return list;
    }

    public int InsertDonor(Donor donor)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Donors (FullName, Address, BloodGroup, Phone, LastDonationDate, IsAvailable)
            VALUES ($name, $addr, $bg, $phone, $lastDate, $avail);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$name", donor.FullName);
        cmd.Parameters.AddWithValue("$addr", donor.Address);
        cmd.Parameters.AddWithValue("$bg", donor.BloodGroup);
        cmd.Parameters.AddWithValue("$phone", donor.Phone);
        cmd.Parameters.AddWithValue("$lastDate", donor.LastDonationDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$avail", donor.IsAvailable ? 1 : 0);

        int id = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        donor.Id = id;
        return id;
    }

    public void UpdateDonorLastDonationDate(int donorId, DateOnly lastDonationDate)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Donors SET LastDonationDate = $lastDate WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$lastDate", lastDonationDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$id", donorId);
        cmd.ExecuteNonQuery();
    }

    // --- User Accounts ---
    public List<StoredUserAccount> LoadAllUserAccounts()
    {
        var list = new List<StoredUserAccount>();
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Phone, Password, FullName, Address, BloodGroup, DonorId FROM UserAccounts;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new StoredUserAccount(
                Phone: reader.GetString(0),
                Password: reader.GetString(1),
                FullName: reader.GetString(2),
                Address: reader.GetString(3),
                BloodGroup: reader.GetString(4),
                DonorId: reader.GetInt32(5)
            ));
        }
        return list;
    }

    public void UpsertUserAccount(StoredUserAccount account)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO UserAccounts (Phone, Password, FullName, Address, BloodGroup, DonorId)
            VALUES ($phone, $pass, $name, $addr, $bg, $donorId);
            """;
        cmd.Parameters.AddWithValue("$phone", account.Phone);
        cmd.Parameters.AddWithValue("$pass", account.Password);
        cmd.Parameters.AddWithValue("$name", account.FullName);
        cmd.Parameters.AddWithValue("$addr", account.Address);
        cmd.Parameters.AddWithValue("$bg", account.BloodGroup);
        cmd.Parameters.AddWithValue("$donorId", account.DonorId);
        cmd.ExecuteNonQuery();
    }

    // --- Blood Requests ---
    public List<BloodRequest> LoadAllRequests()
    {
        var list = new List<BloodRequest>();
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, HospitalName, HospitalAddress, ContactPhone, BloodGroup, NeededDonors,
                   Urgency, Status, Latitude, Longitude, PublishedBy, Announcement, CreatedAt
            FROM BloodRequests ORDER BY Id;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new BloodRequest
            {
                Id = reader.GetInt32(0),
                HospitalName = reader.GetString(1),
                HospitalAddress = reader.GetString(2),
                ContactPhone = reader.GetString(3),
                BloodGroup = reader.GetString(4),
                NeededDonors = reader.GetInt32(5),
                Urgency = reader.GetString(6),
                Status = reader.GetString(7),
                Latitude = reader.GetDouble(8),
                Longitude = reader.GetDouble(9),
                PublishedBy = reader.GetString(10),
                Announcement = reader.GetString(11),
                CreatedAt = DateTime.Parse(reader.GetString(12), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            });
        }
        return list;
    }

    public int InsertRequest(BloodRequest req)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO BloodRequests
                (HospitalName, HospitalAddress, ContactPhone, BloodGroup, NeededDonors, Urgency, Status,
                 Latitude, Longitude, PublishedBy, Announcement, CreatedAt)
            VALUES
                ($hName, $hAddr, $phone, $bg, $needed, $urgency, $status,
                 $lat, $lon, $pubBy, $ann, $created);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$hName", req.HospitalName);
        cmd.Parameters.AddWithValue("$hAddr", req.HospitalAddress);
        cmd.Parameters.AddWithValue("$phone", req.ContactPhone);
        cmd.Parameters.AddWithValue("$bg", req.BloodGroup);
        cmd.Parameters.AddWithValue("$needed", req.NeededDonors);
        cmd.Parameters.AddWithValue("$urgency", req.Urgency);
        cmd.Parameters.AddWithValue("$status", req.Status);
        cmd.Parameters.AddWithValue("$lat", req.Latitude);
        cmd.Parameters.AddWithValue("$lon", req.Longitude);
        cmd.Parameters.AddWithValue("$pubBy", req.PublishedBy);
        cmd.Parameters.AddWithValue("$ann", req.Announcement);
        cmd.Parameters.AddWithValue("$created", req.CreatedAt.ToString("O", CultureInfo.InvariantCulture));

        int id = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        req.Id = id;
        return id;
    }

    public void UpdateRequestProgress(int requestId, int neededDonors, string status)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE BloodRequests SET NeededDonors = $needed, Status = $status WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$needed", neededDonors);
        cmd.Parameters.AddWithValue("$status", status);
        cmd.Parameters.AddWithValue("$id", requestId);
        cmd.ExecuteNonQuery();
    }

    // --- Volunteer Responses ---
    public List<VolunteerResponse> LoadAllResponses()
    {
        var list = new List<VolunteerResponse>();
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, RequestId, DonorId, DonorName, DonorPhone, DonorBloodGroup,
                   MatchType, Status, EstimatedArrivalMinutes, Note, CreatedAt
            FROM VolunteerResponses ORDER BY Id;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new VolunteerResponse
            {
                Id = reader.GetInt32(0),
                RequestId = reader.GetInt32(1),
                DonorId = reader.GetInt32(2),
                DonorName = reader.GetString(3),
                DonorPhone = reader.GetString(4),
                DonorBloodGroup = reader.GetString(5),
                MatchType = reader.GetString(6),
                Status = reader.GetString(7),
                EstimatedArrivalMinutes = reader.GetInt32(8),
                Note = reader.GetString(9),
                CreatedAt = DateTime.Parse(reader.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            });
        }
        return list;
    }

    public int InsertResponse(VolunteerResponse resp)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO VolunteerResponses
                (RequestId, DonorId, DonorName, DonorPhone, DonorBloodGroup, MatchType,
                 Status, EstimatedArrivalMinutes, Note, CreatedAt)
            VALUES
                ($reqId, $donorId, $dName, $dPhone, $dBg, $mType,
                 $status, $eta, $note, $created);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$reqId", resp.RequestId);
        cmd.Parameters.AddWithValue("$donorId", resp.DonorId);
        cmd.Parameters.AddWithValue("$dName", resp.DonorName);
        cmd.Parameters.AddWithValue("$dPhone", resp.DonorPhone);
        cmd.Parameters.AddWithValue("$dBg", resp.DonorBloodGroup);
        cmd.Parameters.AddWithValue("$mType", resp.MatchType);
        cmd.Parameters.AddWithValue("$status", resp.Status);
        cmd.Parameters.AddWithValue("$eta", resp.EstimatedArrivalMinutes);
        cmd.Parameters.AddWithValue("$note", resp.Note);
        cmd.Parameters.AddWithValue("$created", resp.CreatedAt.ToString("O", CultureInfo.InvariantCulture));

        int id = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        resp.Id = id;
        return id;
    }

    public void UpdateResponseStatus(int responseId, string status)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE VolunteerResponses SET Status = $status WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$status", status);
        cmd.Parameters.AddWithValue("$id", responseId);
        cmd.ExecuteNonQuery();
    }

    // --- Donation History ("когда сдал, какую кровь сдал") ---
    public DonationHistoryRecord InsertDonationRecord(
        int donorId,
        string donorName,
        string donorPhone,
        string bloodGroup,
        string componentType,
        int volumeMl,
        string hospitalName,
        int? requestId,
        string confirmedBy,
        DateTime donatedAt)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO DonationHistory
                (DonorId, DonorName, DonorPhone, BloodGroup, ComponentType, VolumeMl,
                 HospitalName, RequestId, ConfirmedBy, DonatedAt)
            VALUES
                ($donorId, $dName, $dPhone, $bg, $comp, $vol,
                 $hName, $reqId, $confBy, $donatedAt);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$donorId", donorId);
        cmd.Parameters.AddWithValue("$dName", donorName);
        cmd.Parameters.AddWithValue("$dPhone", donorPhone);
        cmd.Parameters.AddWithValue("$bg", bloodGroup);
        cmd.Parameters.AddWithValue("$comp", componentType);
        cmd.Parameters.AddWithValue("$vol", volumeMl);
        cmd.Parameters.AddWithValue("$hName", hospitalName);
        cmd.Parameters.AddWithValue("$reqId", requestId.HasValue ? requestId.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$confBy", confirmedBy);
        cmd.Parameters.AddWithValue("$donatedAt", donatedAt.ToString("O", CultureInfo.InvariantCulture));

        int id = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        return new DonationHistoryRecord(
            Id: id,
            DonorId: donorId,
            DonorName: donorName,
            DonorPhone: donorPhone,
            BloodGroup: bloodGroup,
            ComponentType: componentType,
            VolumeMl: volumeMl,
            HospitalName: hospitalName,
            RequestId: requestId,
            ConfirmedBy: confirmedBy,
            DonatedAt: donatedAt
        );
    }

    public List<DonationHistoryRecord> GetDonationHistory(int? donorId = null, int limit = 100)
    {
        var list = new List<DonationHistoryRecord>();
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();

        if (donorId.HasValue)
        {
            cmd.CommandText = """
                SELECT Id, DonorId, DonorName, DonorPhone, BloodGroup, ComponentType, VolumeMl,
                       HospitalName, RequestId, ConfirmedBy, DonatedAt
                FROM DonationHistory
                WHERE DonorId = $donorId
                ORDER BY DonatedAt DESC, Id DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$donorId", donorId.Value);
        }
        else
        {
            cmd.CommandText = """
                SELECT Id, DonorId, DonorName, DonorPhone, BloodGroup, ComponentType, VolumeMl,
                       HospitalName, RequestId, ConfirmedBy, DonatedAt
                FROM DonationHistory
                ORDER BY DonatedAt DESC, Id DESC
                LIMIT $limit;
                """;
        }
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new DonationHistoryRecord(
                Id: reader.GetInt32(0),
                DonorId: reader.GetInt32(1),
                DonorName: reader.GetString(2),
                DonorPhone: reader.GetString(3),
                BloodGroup: reader.GetString(4),
                ComponentType: reader.GetString(5),
                VolumeMl: reader.GetInt32(6),
                HospitalName: reader.GetString(7),
                RequestId: reader.IsDBNull(8) ? null : reader.GetInt32(8),
                ConfirmedBy: reader.GetString(9),
                DonatedAt: DateTime.Parse(reader.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            ));
        }

        return list;
    }
}
