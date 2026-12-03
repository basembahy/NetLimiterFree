using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using NetLimiterPro.Core.Models;
using NetLimiterPro.Core.Utilities;

namespace NetLimiterPro.Core.Storage;

public sealed class StatsDatabase : IDisposable
{
    private readonly string _connectionString;
    private readonly object _dbLock = new();
    private long _nextDetailCleanup;

    internal readonly record struct StatsDelta(long Minute, string Key, string Name, string Zone,
        long Download, long Upload, string SampleIp = "");

    public StatsDatabase(string? dbPath = null)
    {
        var path = dbPath ?? DataPaths.StatsDbFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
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
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
PRAGMA journal_mode=WAL;
PRAGMA synchronous=NORMAL;

CREATE TABLE IF NOT EXISTS traffic_hourly (
    hour_utc INTEGER NOT NULL,
    app_path TEXT NOT NULL,
    app_name TEXT NOT NULL,
    zone TEXT NOT NULL,
    dl_bytes INTEGER NOT NULL DEFAULT 0,
    ul_bytes INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (hour_utc, app_path, zone)
);
CREATE INDEX IF NOT EXISTS idx_traffic_hourly_time ON traffic_hourly(hour_utc);
CREATE INDEX IF NOT EXISTS idx_traffic_hourly_app ON traffic_hourly(app_path);

CREATE TABLE IF NOT EXISTS website_hourly (
    hour_utc INTEGER NOT NULL,
    host_key TEXT NOT NULL,
    display_host TEXT NOT NULL,
    sample_ip TEXT NOT NULL DEFAULT '',
    zone TEXT NOT NULL,
    dl_bytes INTEGER NOT NULL DEFAULT 0,
    ul_bytes INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (hour_utc, host_key, zone)
);
CREATE INDEX IF NOT EXISTS idx_website_hourly_time ON website_hourly(hour_utc);
CREATE INDEX IF NOT EXISTS idx_website_hourly_host ON website_hourly(host_key);

CREATE TABLE IF NOT EXISTS traffic_minute (
    minute_utc INTEGER NOT NULL,
    app_path TEXT NOT NULL,
    app_name TEXT NOT NULL,
    zone TEXT NOT NULL,
    dl_bytes INTEGER NOT NULL,
    ul_bytes INTEGER NOT NULL,
    PRIMARY KEY (minute_utc, app_path, zone)
) WITHOUT ROWID;

CREATE TABLE IF NOT EXISTS website_minute (
    minute_utc INTEGER NOT NULL,
    host_key TEXT NOT NULL,
    display_host TEXT NOT NULL,
    sample_ip TEXT NOT NULL,
    zone TEXT NOT NULL,
    dl_bytes INTEGER NOT NULL,
    ul_bytes INTEGER NOT NULL,
    PRIMARY KEY (minute_utc, host_key, zone)
) WITHOUT ROWID;

CREATE TABLE IF NOT EXISTS connection_history (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    start_utc INTEGER NOT NULL,
    end_utc INTEGER NOT NULL,
    app_path TEXT NOT NULL,
    app_name TEXT NOT NULL,
    protocol TEXT NOT NULL,
    local_ip TEXT NOT NULL,
    local_port INTEGER NOT NULL,
    remote_ip TEXT NOT NULL,
    remote_host TEXT NOT NULL,
    remote_port INTEGER NOT NULL,
    zone TEXT NOT NULL,
    dl_bytes INTEGER NOT NULL DEFAULT 0,
    ul_bytes INTEGER NOT NULL DEFAULT 0,
    action TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_conn_history_time ON connection_history(end_utc DESC);
CREATE INDEX IF NOT EXISTS idx_conn_history_app ON connection_history(app_name);

CREATE TABLE IF NOT EXISTS quota_usage (
    rule_id TEXT NOT NULL,
    period_key TEXT NOT NULL,
    dl_bytes INTEGER NOT NULL DEFAULT 0,
    ul_bytes INTEGER NOT NULL DEFAULT 0,
    updated_utc INTEGER NOT NULL,
    PRIMARY KEY (rule_id, period_key)
);

CREATE TABLE IF NOT EXISTS blocker_log (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    timestamp_utc INTEGER NOT NULL,
    app_name TEXT NOT NULL,
    app_path TEXT NOT NULL,
    pid INTEGER NOT NULL,
    remote_ip TEXT NOT NULL,
    remote_host TEXT NOT NULL,
    remote_port INTEGER NOT NULL,
    local_port INTEGER NOT NULL,
    protocol TEXT NOT NULL,
    direction TEXT NOT NULL,
    zone TEXT NOT NULL,
    action TEXT NOT NULL,
    rule_name TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_blocker_time ON blocker_log(timestamp_utc DESC);
";
            cmd.ExecuteNonQuery();
        }
    }

    public static long TruncateToHourEpoch(DateTime utc)
    {
        var truncated = new DateTime(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, DateTimeKind.Utc);
        return new DateTimeOffset(truncated).ToUnixTimeSeconds();
    }

    public void RecordTrafficDeltas(IEnumerable<(string AppPath, string AppName, string Zone, long DlDelta, long UlDelta)> deltas, DateTime utcNow)
    {
        long minute = MinuteEpoch(utcNow);
        RecordStatsBatch(deltas.Select(d => new StatsDelta(minute,
            string.IsNullOrEmpty(d.AppPath) ? d.AppName : d.AppPath, d.AppName, d.Zone, d.DlDelta, d.UlDelta)), []);
    }

    internal static long MinuteEpoch(DateTime utc) => new DateTimeOffset(utc).ToUnixTimeSeconds() / 60 * 60;

    internal void RecordStatsBatch(IEnumerable<StatsDelta> apps, IEnumerable<StatsDelta> websites)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            WriteDeltas(conn, tx, apps, "traffic", "app_path", "app_name");
            WriteDeltas(conn, tx, websites, "website", "host_key", "display_host", hasSampleIp: true);

            long hour = TruncateToHourEpoch(DateTime.UtcNow);
            bool prune = hour >= _nextDetailCleanup;
            if (prune)
            {
                using var cleanup = conn.CreateCommand();
                cleanup.Transaction = tx;
                cleanup.CommandText = """
                    DELETE FROM traffic_minute WHERE minute_utc < $cutoff;
                    DELETE FROM website_minute WHERE minute_utc < $cutoff;
                    """;
                cleanup.Parameters.AddWithValue("$cutoff", hour - 2 * 86400);
                cleanup.ExecuteNonQuery();
            }
            tx.Commit();
            if (prune) _nextDetailCleanup = hour + 3600;
        }
    }

    private static void WriteDeltas(SqliteConnection conn, SqliteTransaction tx, IEnumerable<StatsDelta> deltas,
        string table, string key, string name, bool hasSampleIp = false)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        string Upsert(string suffix, string timeColumn, string timeValue) => $"""
            INSERT INTO {table}_{suffix} ({timeColumn}, {key}, {name}, zone, dl_bytes, ul_bytes{(hasSampleIp ? ", sample_ip" : "")})
            VALUES ({timeValue}, $key, $name, $zone, $dl, $ul{(hasSampleIp ? ", $ip" : "")})
            ON CONFLICT({timeColumn}, {key}, zone) DO UPDATE SET
                {name} = COALESCE(NULLIF(excluded.{name}, ''), {name}),
                dl_bytes = dl_bytes + excluded.dl_bytes,
                ul_bytes = ul_bytes + excluded.ul_bytes
                {(hasSampleIp ? ", sample_ip = COALESCE(NULLIF(excluded.sample_ip, ''), sample_ip)" : "")};
            """;
        cmd.CommandText = Upsert("hourly", "hour_utc", "($minute / 3600) * 3600") +
            Upsert("minute", "minute_utc", "$minute");
        var minute = cmd.Parameters.Add("$minute", SqliteType.Integer);
        var id = cmd.Parameters.Add("$key", SqliteType.Text);
        var label = cmd.Parameters.Add("$name", SqliteType.Text);
        var zone = cmd.Parameters.Add("$zone", SqliteType.Text);
        var dl = cmd.Parameters.Add("$dl", SqliteType.Integer);
        var ul = cmd.Parameters.Add("$ul", SqliteType.Integer);
        var ip = hasSampleIp ? cmd.Parameters.Add("$ip", SqliteType.Text) : null;
        foreach (var delta in deltas)
        {
            if (delta.Download <= 0 && delta.Upload <= 0) continue;
            minute.Value = delta.Minute;
            id.Value = delta.Key;
            label.Value = delta.Name;
            zone.Value = delta.Zone;
            dl.Value = Math.Max(0, delta.Download);
            ul.Value = Math.Max(0, delta.Upload);
            if (ip != null) ip.Value = delta.SampleIp;
            cmd.ExecuteNonQuery();
        }
    }

    public Dictionary<string, (long Dl, long Ul)> GetTodayTotalsByApp()
    {
        var result = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = CreateStatsQuery(conn, DateTime.Today.ToUniversalTime(), DateTime.UtcNow, null,
                "SELECT MAX(app_path), SUM(dl_bytes), SUM(ul_bytes) FROM selected GROUP BY LOWER(app_path);");
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                result[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2));
            }
        }
        return result;
    }

    private static SqliteCommand CreateStatsQuery(SqliteConnection conn, DateTime fromUtc, DateTime toUtc,
        string? zoneFilter, string query, bool website = false)
    {
        // Subtract detail outside the window from the two edge hours. Legacy totals have
        // no minute records, so their hours contribute in full when they overlap the range.
        string table = website ? "website" : "traffic";
        string columns = website ? "host_key, display_host, sample_ip, zone" : "app_path, app_name, zone";
        string zone = string.IsNullOrWhiteSpace(zoneFilter) || zoneFilter is "All" or "Any" ? "" : " AND zone = $zone";
        var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            WITH selected AS (
                SELECT hour_utc, {columns}, dl_bytes, ul_bytes FROM {table}_hourly
                WHERE hour_utc BETWEEN $first AND $last{zone} AND $from <= $to
                UNION ALL
                SELECT $first, {columns}, -dl_bytes, -ul_bytes FROM {table}_minute
                WHERE minute_utc >= $first AND minute_utc < $from{zone} AND $from <= $to
                UNION ALL
                SELECT $last, {columns}, -dl_bytes, -ul_bytes FROM {table}_minute
                WHERE minute_utc > $to AND minute_utc < $last + 3600{zone} AND $from <= $to
            )
            {query}
            """;
        cmd.Parameters.AddWithValue("$first", TruncateToHourEpoch(fromUtc));
        cmd.Parameters.AddWithValue("$last", TruncateToHourEpoch(toUtc));
        cmd.Parameters.AddWithValue("$from", MinuteEpoch(fromUtc));
        cmd.Parameters.AddWithValue("$to", MinuteEpoch(toUtc));
        if (zone.Length > 0) cmd.Parameters.AddWithValue("$zone", zoneFilter!);
        return cmd;
    }

    public (long DownloadBytes, long UploadBytes) GetTrafficTotals(DateTime fromUtc, DateTime toUtc, string? zoneFilter = null)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = CreateStatsQuery(conn, fromUtc, toUtc, zoneFilter,
                "SELECT COALESCE(SUM(dl_bytes), 0), COALESCE(SUM(ul_bytes), 0) FROM selected;");
            using var reader = cmd.ExecuteReader();
            reader.Read();
            return (reader.GetInt64(0), reader.GetInt64(1));
        }
    }

    public List<StatsBucket> GetTrafficSeries(DateTime fromUtc, DateTime toUtc, bool groupByDay, string? appPathFilter = null, string? zoneFilter = null)
    {
        long fromEpoch = new DateTimeOffset(fromUtc).ToUnixTimeSeconds();
        long toEpoch = new DateTimeOffset(toUtc).ToUnixTimeSeconds();
        long bucketSize = groupByDay ? 86400 : 3600;

        var raw = new Dictionary<long, (long Dl, long Ul)>();
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            var sb = new StringBuilder(@"
SELECT (hour_utc / $bs) * $bs AS bucket, SUM(dl_bytes), SUM(ul_bytes)
FROM selected");

            if (!string.IsNullOrWhiteSpace(appPathFilter))
                sb.Append(" WHERE LOWER(app_path) = LOWER($app)");

            sb.Append(" GROUP BY bucket ORDER BY bucket ASC;");
            using var cmd = CreateStatsQuery(conn, fromUtc, toUtc, zoneFilter, sb.ToString());
            cmd.Parameters.AddWithValue("$bs", bucketSize);
            if (!string.IsNullOrWhiteSpace(appPathFilter))
                cmd.Parameters.AddWithValue("$app", appPathFilter);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                raw[r.GetInt64(0)] = (r.GetInt64(1), r.GetInt64(2));
            }
        }

        // Fill continuous timeline buckets for clean charts
        var list = new List<StatsBucket>();
        long cursor = (fromEpoch / bucketSize) * bucketSize;
        long end = (toEpoch / bucketSize) * bucketSize;
        int guard = 0;
        while (cursor <= end && guard++ < 400)
        {
            var dt = DateTimeOffset.FromUnixTimeSeconds(cursor).LocalDateTime;
            raw.TryGetValue(cursor, out var vals);
            list.Add(new StatsBucket
            {
                BucketUtc = DateTimeOffset.FromUnixTimeSeconds(cursor).UtcDateTime,
                Label = groupByDay ? dt.ToString("MMM dd", CultureInfo.InvariantCulture) : dt.ToString("HH:00"),
                DownloadBytes = vals.Dl,
                UploadBytes = vals.Ul
            });
            cursor += bucketSize;
        }
        return list;
    }

    public List<AppStatsSummary> GetTopApps(DateTime fromUtc, DateTime toUtc, string? zoneFilter = null, int limit = 50)
    {
        var items = new List<AppStatsSummary>();
        long fullGrandTotal = 0;

        lock (_dbLock)
        {
            using var conn = OpenConnection();

            // Query true full total across all apps in the selected range so Share% never exceeds 100%
            using (var totCmd = CreateStatsQuery(conn, fromUtc, toUtc, zoneFilter,
                "SELECT COALESCE(SUM(dl_bytes + ul_bytes), 0) FROM selected;"))
            {
                fullGrandTotal = Convert.ToInt64(totCmd.ExecuteScalar() ?? 0L);
            }

            using var cmd = CreateStatsQuery(conn, fromUtc, toUtc, zoneFilter, """
                SELECT MAX(app_path), MAX(app_name), SUM(dl_bytes) AS dl, SUM(ul_bytes) AS ul
                FROM selected GROUP BY LOWER(app_path)
                HAVING dl > 0 OR ul > 0
                ORDER BY (dl + ul) DESC LIMIT $lim;
                """);
            cmd.Parameters.AddWithValue("$lim", limit);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                items.Add(new AppStatsSummary
                {
                    AppPath = r.GetString(0),
                    AppName = r.GetString(1),
                    DownloadBytes = Math.Max(0, r.GetInt64(2)),
                    UploadBytes = Math.Max(0, r.GetInt64(3))
                });
            }
        }

        long denom = Math.Max(fullGrandTotal, items.Sum(i => i.TotalBytes));
        if (denom > 0)
        {
            foreach (var it in items)
                it.SharePercent = Math.Clamp((double)it.TotalBytes / denom * 100.0, 0.0, 100.0);
        }
        return items;
    }

    public void RecordWebsiteDeltas(IEnumerable<(string HostKey, string DisplayHost, string SampleIp, string Zone, long DlDelta, long UlDelta)> deltas, DateTime utcNow)
    {
        long minute = MinuteEpoch(utcNow);
        RecordStatsBatch([], deltas.Where(d => !string.IsNullOrWhiteSpace(d.HostKey))
            .Select(d => new StatsDelta(minute, d.HostKey.ToLowerInvariant(),
                d.DisplayHost, d.Zone, d.DlDelta, d.UlDelta, d.SampleIp)));
    }

    public List<StatsBucket> GetWebsiteTrafficSeries(DateTime fromUtc, DateTime toUtc, bool groupByDay, string? hostKeyFilter = null, string? zoneFilter = null)
    {
        long fromEpoch = new DateTimeOffset(fromUtc).ToUnixTimeSeconds();
        long toEpoch = new DateTimeOffset(toUtc).ToUnixTimeSeconds();
        long bucketSize = groupByDay ? 86400 : 3600;

        var raw = new Dictionary<long, (long Dl, long Ul)>();
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            var sb = new StringBuilder(@"
SELECT (hour_utc / $bs) * $bs AS bucket, SUM(dl_bytes), SUM(ul_bytes)
FROM selected");

            if (!string.IsNullOrWhiteSpace(hostKeyFilter))
                sb.Append(" WHERE LOWER(host_key) = LOWER($host)");

            sb.Append(" GROUP BY bucket ORDER BY bucket ASC;");
            using var cmd = CreateStatsQuery(conn, fromUtc, toUtc, zoneFilter, sb.ToString(), website: true);
            cmd.Parameters.AddWithValue("$bs", bucketSize);
            if (!string.IsNullOrWhiteSpace(hostKeyFilter))
                cmd.Parameters.AddWithValue("$host", hostKeyFilter);

            using var r = cmd.ExecuteReader();
            while (r.Read())
                raw[r.GetInt64(0)] = (r.GetInt64(1), r.GetInt64(2));
        }

        var list = new List<StatsBucket>();
        long cursor = (fromEpoch / bucketSize) * bucketSize;
        long end = (toEpoch / bucketSize) * bucketSize;
        int guard = 0;
        while (cursor <= end && guard++ < 400)
        {
            var dt = DateTimeOffset.FromUnixTimeSeconds(cursor).LocalDateTime;
            raw.TryGetValue(cursor, out var vals);
            list.Add(new StatsBucket
            {
                BucketUtc = DateTimeOffset.FromUnixTimeSeconds(cursor).UtcDateTime,
                Label = groupByDay ? dt.ToString("MMM dd", CultureInfo.InvariantCulture) : dt.ToString("HH:00"),
                DownloadBytes = vals.Dl,
                UploadBytes = vals.Ul
            });
            cursor += bucketSize;
        }
        return list;
    }

    public List<WebsiteStatsSummary> GetTopWebsites(DateTime fromUtc, DateTime toUtc, string? zoneFilter = null, int limit = 100)
    {
        long fromEpoch = new DateTimeOffset(fromUtc).ToUnixTimeSeconds();
        long toEpoch = new DateTimeOffset(toUtc).ToUnixTimeSeconds();

        var items = new List<WebsiteStatsSummary>();
        long fullGrandTotal = 0;

        lock (_dbLock)
        {
            using var conn = OpenConnection();

            using (var totCmd = CreateStatsQuery(conn, fromUtc, toUtc, zoneFilter,
                "SELECT COALESCE(SUM(dl_bytes + ul_bytes), 0) FROM selected;", website: true))
            {
                fullGrandTotal = Convert.ToInt64(totCmd.ExecuteScalar() ?? 0L);
            }

            using var cmd = CreateStatsQuery(conn, fromUtc, toUtc, zoneFilter, """
                SELECT MAX(host_key), MAX(display_host), MAX(sample_ip), SUM(dl_bytes) AS dl, SUM(ul_bytes) AS ul
                FROM selected GROUP BY LOWER(host_key)
                HAVING dl > 0 OR ul > 0
                ORDER BY (dl + ul) DESC LIMIT $lim;
                """, website: true);
            cmd.Parameters.AddWithValue("$lim", limit);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                items.Add(new WebsiteStatsSummary
                {
                    HostKey = r.GetString(0),
                    DisplayHost = r.GetString(1),
                    SampleIp = r.GetString(2),
                    DownloadBytes = Math.Max(0, r.GetInt64(3)),
                    UploadBytes = Math.Max(0, r.GetInt64(4))
                });
            }

            // Fallback to connection_history if website_hourly has no rows yet (e.g. upgraded DB)
            if (items.Count == 0)
            {
                using var fbCmd = conn.CreateCommand();
                var fsb = new StringBuilder(@"
SELECT LOWER(CASE WHEN LENGTH(remote_host) > 0 THEN remote_host ELSE remote_ip END) AS hk,
       MAX(CASE WHEN LENGTH(remote_host) > 0 THEN remote_host ELSE remote_ip END) AS dh,
       MAX(remote_ip),
       SUM(MAX(0, dl_bytes)) AS dl,
       SUM(MAX(0, ul_bytes)) AS ul
FROM connection_history
WHERE end_utc >= $from AND end_utc <= $to AND (dl_bytes > 0 OR ul_bytes > 0)");
                if (!string.IsNullOrWhiteSpace(zoneFilter) && zoneFilter != "Any" && zoneFilter != "All")
                    fsb.Append(" AND zone = $zone");
                fsb.Append(" GROUP BY hk ORDER BY (dl + ul) DESC LIMIT $lim;");
                fbCmd.CommandText = fsb.ToString();
                fbCmd.Parameters.AddWithValue("$from", fromEpoch);
                fbCmd.Parameters.AddWithValue("$to", toEpoch);
                fbCmd.Parameters.AddWithValue("$lim", limit);
                if (!string.IsNullOrWhiteSpace(zoneFilter) && zoneFilter != "Any" && zoneFilter != "All")
                    fbCmd.Parameters.AddWithValue("$zone", zoneFilter);

                using var fr = fbCmd.ExecuteReader();
                while (fr.Read())
                {
                    items.Add(new WebsiteStatsSummary
                    {
                        HostKey = fr.GetString(0),
                        DisplayHost = fr.GetString(1),
                        SampleIp = fr.GetString(2),
                        DownloadBytes = Math.Max(0, fr.GetInt64(3)),
                        UploadBytes = Math.Max(0, fr.GetInt64(4))
                    });
                }
            }
        }

        long denom = Math.Max(fullGrandTotal, items.Sum(i => i.TotalBytes));
        if (denom > 0)
        {
            foreach (var it in items)
                it.SharePercent = Math.Clamp((double)it.TotalBytes / denom * 100.0, 0.0, 100.0);
        }
        return items;
    }

    public void RecordConnectionHistory(IEnumerable<ConnectionHistoryRecord> records)
    {
        var list = records.ToList();
        if (list.Count == 0) return;

        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
INSERT INTO connection_history
(start_utc, end_utc, app_path, app_name, protocol, local_ip, local_port, remote_ip, remote_host, remote_port, zone, dl_bytes, ul_bytes, action)
VALUES ($s, $e, $ap, $an, $pr, $li, $lp, $ri, $rh, $rp, $z, $dl, $ul, $act);";

            var pS = cmd.Parameters.Add("$s", SqliteType.Integer);
            var pE = cmd.Parameters.Add("$e", SqliteType.Integer);
            var pAp = cmd.Parameters.Add("$ap", SqliteType.Text);
            var pAn = cmd.Parameters.Add("$an", SqliteType.Text);
            var pPr = cmd.Parameters.Add("$pr", SqliteType.Text);
            var pLi = cmd.Parameters.Add("$li", SqliteType.Text);
            var pLp = cmd.Parameters.Add("$lp", SqliteType.Integer);
            var pRi = cmd.Parameters.Add("$ri", SqliteType.Text);
            var pRh = cmd.Parameters.Add("$rh", SqliteType.Text);
            var pRp = cmd.Parameters.Add("$rp", SqliteType.Integer);
            var pZ = cmd.Parameters.Add("$z", SqliteType.Text);
            var pDl = cmd.Parameters.Add("$dl", SqliteType.Integer);
            var pUl = cmd.Parameters.Add("$ul", SqliteType.Integer);
            var pAct = cmd.Parameters.Add("$act", SqliteType.Text);

            foreach (var rec in list)
            {
                pS.Value = new DateTimeOffset(rec.StartTimeUtc).ToUnixTimeSeconds();
                pE.Value = new DateTimeOffset(rec.EndTimeUtc).ToUnixTimeSeconds();
                pAp.Value = rec.AppPath;
                pAn.Value = rec.AppName;
                pPr.Value = rec.Protocol;
                pLi.Value = rec.LocalIp;
                pLp.Value = rec.LocalPort;
                pRi.Value = rec.RemoteIp;
                pRh.Value = rec.RemoteHost;
                pRp.Value = rec.RemotePort;
                pZ.Value = rec.Zone;
                pDl.Value = rec.DownloadBytes;
                pUl.Value = rec.UploadBytes;
                pAct.Value = rec.Action;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public List<ConnectionHistoryRecord> QueryConnectionHistory(string? search = null, string? actionFilter = null, int limit = 500)
    {
        var list = new List<ConnectionHistoryRecord>();
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            var sb = new StringBuilder(@"
SELECT id, start_utc, end_utc, app_path, app_name, protocol, local_ip, local_port, remote_ip, remote_host, remote_port, zone, dl_bytes, ul_bytes, action
FROM connection_history WHERE 1=1");

            if (!string.IsNullOrWhiteSpace(search))
                sb.Append(" AND (LOWER(app_name) LIKE $q OR LOWER(remote_ip) LIKE $q OR LOWER(remote_host) LIKE $q OR CAST(remote_port AS TEXT) LIKE $q)");
            if (!string.IsNullOrWhiteSpace(actionFilter) && actionFilter != "All")
                sb.Append(" AND action = $act");

            sb.Append(" ORDER BY end_utc DESC, id DESC LIMIT $lim;");
            cmd.CommandText = sb.ToString();
            if (!string.IsNullOrWhiteSpace(search))
                cmd.Parameters.AddWithValue("$q", $"%{search.Trim().ToLowerInvariant()}%");
            if (!string.IsNullOrWhiteSpace(actionFilter) && actionFilter != "All")
                cmd.Parameters.AddWithValue("$act", actionFilter);
            cmd.Parameters.AddWithValue("$lim", limit);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new ConnectionHistoryRecord
                {
                    Id = r.GetInt64(0),
                    StartTimeUtc = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(1)).UtcDateTime,
                    EndTimeUtc = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(2)).UtcDateTime,
                    AppPath = r.GetString(3),
                    AppName = r.GetString(4),
                    Protocol = r.GetString(5),
                    LocalIp = r.GetString(6),
                    LocalPort = r.GetInt32(7),
                    RemoteIp = r.GetString(8),
                    RemoteHost = r.GetString(9),
                    RemotePort = r.GetInt32(10),
                    Zone = r.GetString(11),
                    DownloadBytes = r.GetInt64(12),
                    UploadBytes = r.GetInt64(13),
                    Action = r.GetString(14)
                });
            }
        }
        return list;
    }

    public void RecordBlockerEvent(BlockerEvent ev)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT INTO blocker_log (timestamp_utc, app_name, app_path, pid, remote_ip, remote_host, remote_port, local_port, protocol, direction, zone, action, rule_name)
VALUES ($ts, $an, $ap, $pid, $ri, $rh, $rp, $lp, $pr, $dir, $z, $act, $rn);";
            cmd.Parameters.AddWithValue("$ts", new DateTimeOffset(ev.TimestampUtc).ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$an", ev.AppName);
            cmd.Parameters.AddWithValue("$ap", ev.AppPath);
            cmd.Parameters.AddWithValue("$pid", ev.Pid);
            cmd.Parameters.AddWithValue("$ri", ev.RemoteIp);
            cmd.Parameters.AddWithValue("$rh", ev.RemoteHost);
            cmd.Parameters.AddWithValue("$rp", ev.RemotePort);
            cmd.Parameters.AddWithValue("$lp", ev.LocalPort);
            cmd.Parameters.AddWithValue("$pr", ev.Protocol.ToString());
            cmd.Parameters.AddWithValue("$dir", ev.Direction.ToString());
            cmd.Parameters.AddWithValue("$z", ev.Zone.ToString());
            cmd.Parameters.AddWithValue("$act", ev.Action.ToString());
            cmd.Parameters.AddWithValue("$rn", ev.RuleName);
            cmd.ExecuteNonQuery();
        }
    }

    public List<BlockerEvent> GetRecentBlockerEvents(int limit = 200)
    {
        var list = new List<BlockerEvent>();
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT id, timestamp_utc, app_name, app_path, pid, remote_ip, remote_host, remote_port, local_port, protocol, direction, zone, action, rule_name
FROM blocker_log ORDER BY timestamp_utc DESC, id DESC LIMIT $lim;";
            cmd.Parameters.AddWithValue("$lim", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new BlockerEvent
                {
                    Id = r.GetInt64(0),
                    TimestampUtc = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(1)).UtcDateTime,
                    AppName = r.GetString(2),
                    AppPath = r.GetString(3),
                    Pid = r.GetInt32(4),
                    RemoteIp = r.GetString(5),
                    RemoteHost = r.GetString(6),
                    RemotePort = r.GetInt32(7),
                    LocalPort = r.GetInt32(8),
                    Protocol = Enum.TryParse<ProtocolType>(r.GetString(9), out var p) ? p : ProtocolType.TCP,
                    Direction = Enum.TryParse<TrafficDirection>(r.GetString(10), out var d) ? d : TrafficDirection.Outbound,
                    Zone = Enum.TryParse<NetworkZone>(r.GetString(11), out var z) ? z : NetworkZone.Internet,
                    Action = Enum.TryParse<BlockerAction>(r.GetString(12), out var a) ? a : BlockerAction.Deny,
                    RuleName = r.GetString(13)
                });
            }
        }
        return list;
    }

    public (long DlBytes, long UlBytes) GetQuotaUsage(string ruleId, string periodKey)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT dl_bytes, ul_bytes FROM quota_usage WHERE rule_id = $r AND period_key = $p;";
            cmd.Parameters.AddWithValue("$r", ruleId);
            cmd.Parameters.AddWithValue("$p", periodKey);
            using var r = cmd.ExecuteReader();
            if (r.Read()) return (r.GetInt64(0), r.GetInt64(1));
        }
        return (0, 0);
    }

    public void UpsertQuotaUsage(string ruleId, string periodKey, long dlBytes, long ulBytes)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT INTO quota_usage (rule_id, period_key, dl_bytes, ul_bytes, updated_utc)
VALUES ($r, $p, $dl, $ul, $u)
ON CONFLICT(rule_id, period_key) DO UPDATE SET
    dl_bytes = excluded.dl_bytes,
    ul_bytes = excluded.ul_bytes,
    updated_utc = excluded.updated_utc;";
            cmd.Parameters.AddWithValue("$r", ruleId);
            cmd.Parameters.AddWithValue("$p", periodKey);
            cmd.Parameters.AddWithValue("$dl", dlBytes);
            cmd.Parameters.AddWithValue("$ul", ulBytes);
            cmd.Parameters.AddWithValue("$u", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
    }

    public void ResetQuotaUsage(string ruleId)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM quota_usage WHERE rule_id = $r;";
            cmd.Parameters.AddWithValue("$r", ruleId);
            cmd.ExecuteNonQuery();
        }
    }

    public void PurgeOldData(int statsRetentionDays, int historyRetentionDays)
    {
        long statsCutoff = DateTimeOffset.UtcNow.AddDays(-Math.Max(1, statsRetentionDays)).ToUnixTimeSeconds();
        long histCutoff = DateTimeOffset.UtcNow.AddDays(-Math.Max(1, historyRetentionDays)).ToUnixTimeSeconds();
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
DELETE FROM traffic_hourly WHERE hour_utc < $sc;
DELETE FROM website_hourly WHERE hour_utc < $sc;
DELETE FROM traffic_minute WHERE (minute_utc / 3600) * 3600 < $sc;
DELETE FROM website_minute WHERE (minute_utc / 3600) * 3600 < $sc;
DELETE FROM connection_history WHERE end_utc < $hc;
DELETE FROM blocker_log WHERE timestamp_utc < $hc;";
            cmd.Parameters.AddWithValue("$sc", statsCutoff);
            cmd.Parameters.AddWithValue("$hc", histCutoff);
            cmd.ExecuteNonQuery();
        }
    }

    public void ClearAllStats()
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM traffic_hourly; DELETE FROM website_hourly;
                DELETE FROM traffic_minute; DELETE FROM website_minute;
                DELETE FROM connection_history; DELETE FROM blocker_log;
                """;
            cmd.ExecuteNonQuery();
        }
    }

    public void ExportStatsCsv(string filePath, DateTime fromUtc, DateTime toUtc)
    {
        var apps = GetTopApps(fromUtc, toUtc, null, 1000);
        var sb = new StringBuilder();
        sb.AppendLine("AppName,AppPath,DownloadBytes,UploadBytes,TotalBytes,DownloadFormatted,UploadFormatted,SharePercent");
        foreach (var a in apps)
        {
            sb.AppendLine($"\"{a.AppName.Replace("\"", "\"\"")}\",\"{a.AppPath.Replace("\"", "\"\"")}\",{a.DownloadBytes},{a.UploadBytes},{a.TotalBytes},\"{FormatHelper.FormatBytes(a.DownloadBytes)}\",\"{FormatHelper.FormatBytes(a.UploadBytes)}\",{a.SharePercent:0.00}");
        }
        File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
    }

    public void Dispose() { }
}
