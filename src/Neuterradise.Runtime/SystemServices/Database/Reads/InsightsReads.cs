using Microsoft.Data.Sqlite;
using Neuterradise.App.Media;

namespace Neuterradise.App.SystemServices.Database.Reads;

public enum InsightTab { Overview, Profiles, Media, Taxonomy, Timeline }
public enum InsightMetric
{
    Count, Images, Videos, Models, Favorites, Rating, Size, Duration, Tags, Connections, Shared, Created, Latest,
    Pixels, Width, Height, Added, Associations, Meshes, Materials, Components,
    Categories, CategoryMedia, CategorySize, Pairs, Unused, SingleUse, Untagged, Uncategorized,
    Months, Days, Years
}

public sealed record InsightFilter(InsightTab Tab, InsightMetric Metric, int Limit = 25, bool Ascending = false,
    string? Category = null, string? Tag = null, bool Favorites = false, string? Type = null,
    long? From = null, long? Until = null)
{
    public InsightFilter ReconcileVocabulary((string Id, string Name)[] categories, (string Id, string Name)[] tags)
    {
        var category = Category != null && !categories.Any(c => c.Id == Category) ? null : Category;
        var tag = Tag != null && !tags.Any(t => t.Id == Tag) ? null : Tag;
        return category == Category && tag == Tag ? this : this with { Category = category, Tag = tag };
    }
}
public sealed record InsightRow(string Id, string Name, long Value, string? Owner = null, string? Artwork = null);
public sealed record InsightTotals(long Profiles, long Images, long Videos, long Models, long? Bytes, long? Duration,
    long Favorites, long Tags, long FavoriteProfiles);
public sealed record InsightPeriod(string Label, long Profiles, long Images, long Videos, long Models, long? Bytes,
    long? CumulativeBytes)
{
    public long Count => Images + Videos + Models;
}
public sealed record InsightResult(IReadOnlyList<InsightRow> Rows, InsightTotals Totals,
    IReadOnlyList<InsightPeriod> Periods, IReadOnlyDictionary<InsightMetric, InsightRow> Records);

/// <summary>Queries run only on explicit Insights requests. Profile dates refer to creation,
/// media dates to admission. Secondary relations never contribute to owned totals.</summary>
public sealed class InsightsReads(CatalogDb catalog)
{
    private const string Visible = "visibility='PUBLISHED' AND trashed_at_ms IS NULL";
    private static string Source(InsightFilter f, bool ownerFirst = false)
    {
        var profiles = f.Tab == InsightTab.Profiles;
        // Whole-library records have no date filter. Read ownership links before looking up
        // media by ID to avoid random metadata reads in admission-date order.
        var relation = ownerFirst ? "profile_media pm CROSS JOIN media m" : "media m JOIN profile_media pm";
        var scope = (f.Category is null ? "" : " AND category_id=$category")
            + (f.Tag is null ? "" : " AND EXISTS (SELECT 1 FROM profile_tags t WHERE t.profile_id=profiles.profile_id AND t.tag_id=$tag)")
            + (profiles && f.Favorites ? " AND is_favorite=1" : "")
            + (profiles ? Period("created_at_ms", f) : "");
        var media = (f.Tab == InsightTab.Media && f.Favorites ? " AND m.is_favorite=1" : "")
            + (f.Type is null ? "" : " AND m.media_type=$type")
            + (profiles ? "" : Period("m.added_to_library_at_ms", f));
        return $"""
            WITH people AS (
                SELECT profile_id, COALESCE(display_name, '#' || unknown_sequence) AS label, category_id,
                       rating, is_favorite, created_at_ms FROM profiles WHERE {Visible}{scope}
            ), items AS (
                SELECT pm.profile_id, m.media_id, m.media_type, m.byte_length, m.is_favorite, m.added_to_library_at_ms,
                       COALESCE(m.current_managed_file_name,m.original_file_name,m.media_type) AS label
                FROM {relation} ON pm.media_id=m.media_id AND pm.relation_type='OWNER'
                    AND pm.publication_import_unit_id IS NULL
                {(profiles ? "" : "JOIN people p ON p.profile_id=pm.profile_id")}
                WHERE m.state='ACTIVE' AND m.trashed_at_ms IS NULL{media}
            )
            """;
    }

    private static string Period(string field, InsightFilter f) =>
        (f.From.HasValue ? $" AND {field}>=$from" : "") + (f.Until.HasValue ? $" AND {field}<$until" : "");

    private static string Ranking(InsightFilter f, bool ownerFirst)
    {
        var metric = f.Metric;
        var order = f.Ascending ? "ASC" : "DESC";
        var query = f.Tab switch
        {
            InsightTab.Profiles => Profiles(metric),
            InsightTab.Media => Media(metric),
            InsightTab.Taxonomy => Taxonomy(metric),
            _ => throw new ArgumentOutOfRangeException(nameof(f))
        };
        // Filtering a correlated score also used by ORDER BY can evaluate it twice.
        // Counts always exist. Compute nullable media aggregates once per Profile.
        var aggregate = f.Tab == InsightTab.Profiles &&
            metric is InsightMetric.Size or InsightMetric.Duration or InsightMetric.Latest;
        var nullable = f.Tab != InsightTab.Profiles || aggregate || metric == InsightMetric.Rating;
        return $"""
            {Source(f, ownerFirst)}, ranked AS {(aggregate ? "MATERIALIZED" : "")} ({query})
            SELECT id, name, score, owner FROM ranked {(nullable ? "WHERE score IS NOT NULL" : "")}
            ORDER BY score {order}, name COLLATE NOCASE, id LIMIT $limit
            """;
    }

    private static string Profiles(InsightMetric metric)
    {
        var value = metric switch
        {
            InsightMetric.Rating => "p.rating",
            InsightMetric.Created => "p.created_at_ms",
            InsightMetric.Tags => "(SELECT count(*) FROM profile_tags t WHERE t.profile_id=p.profile_id)",
            InsightMetric.Connections => """
                (SELECT count(*) FROM related_profile_summary r JOIN profiles other ON other.profile_id =
                    CASE WHEN r.profile_id_low=p.profile_id THEN r.profile_id_high ELSE r.profile_id_low END
                 WHERE (r.profile_id_low=p.profile_id OR r.profile_id_high=p.profile_id)
                 AND other.visibility='PUBLISHED' AND other.trashed_at_ms IS NULL)
                """,
            _ => null
        };
        if (value is not null) return $"SELECT p.profile_id id,p.label name,{value} score,NULL owner FROM people p";
        var aggregate = metric switch
        {
            InsightMetric.Count => "count(i.media_id)",
            InsightMetric.Images => "count(*) FILTER(WHERE i.media_type='IMAGE')",
            InsightMetric.Videos => "count(*) FILTER(WHERE i.media_type='VIDEO')",
            InsightMetric.Models => "count(*) FILTER(WHERE i.media_type='MODEL')",
            InsightMetric.Favorites => "count(*) FILTER(WHERE i.is_favorite=1)",
            InsightMetric.Size => "sum(i.byte_length)",
            InsightMetric.Duration => "sum(md.duration_ms) FILTER(WHERE i.media_type='VIDEO')",
            InsightMetric.Latest => "max(i.added_to_library_at_ms)",
            InsightMetric.Shared => """
                count(*) FILTER(WHERE EXISTS (SELECT 1 FROM profile_media link JOIN profiles other ON other.profile_id=link.profile_id
                 WHERE link.media_id=i.media_id AND link.profile_id<>i.profile_id AND link.publication_import_unit_id IS NULL
                 AND other.visibility='PUBLISHED' AND other.trashed_at_ms IS NULL))
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(metric))
        };
        var metadata = metric == InsightMetric.Duration ? "LEFT JOIN media_metadata md ON i.media_type='VIDEO' AND md.media_id=i.media_id" : "";
        return $"""
            SELECT p.profile_id id,p.label name,
                   (SELECT {aggregate} FROM items i {metadata} WHERE i.profile_id=p.profile_id) score,NULL owner
            FROM people p
            """;
    }

    private static string Media(InsightMetric metric)
    {
        var value = metric switch
        {
            InsightMetric.Size => "i.byte_length",
            InsightMetric.Pixels => "md.width*md.height",
            InsightMetric.Width => "md.width",
            InsightMetric.Height => "md.height",
            InsightMetric.Added => "i.added_to_library_at_ms",
            InsightMetric.Duration => "CASE WHEN i.media_type='VIDEO' THEN md.duration_ms END",
            InsightMetric.Associations => """
                (SELECT count(DISTINCT link.profile_id) FROM profile_media link JOIN profiles other ON other.profile_id=link.profile_id
                 WHERE link.media_id=i.media_id AND link.profile_id<>i.profile_id AND link.publication_import_unit_id IS NULL
                 AND other.visibility='PUBLISHED' AND other.trashed_at_ms IS NULL)
                """,
            InsightMetric.Components => "CASE WHEN i.media_type='MODEL' THEN (SELECT nullif(count(*),0) FROM media_components c WHERE c.media_id=i.media_id) END",
            InsightMetric.Meshes => ModelCount("meshCount"),
            InsightMetric.Materials => ModelCount("materialCount"),
            _ => throw new ArgumentOutOfRangeException(nameof(metric))
        };
        var metadata = value.Contains("md.", StringComparison.Ordinal) ? "JOIN media_metadata md ON md.media_id=i.media_id" : "";
        return $"SELECT i.media_id id,i.label name,{value} score,i.profile_id owner FROM items i {metadata}";
    }

    private static string ModelCount(string key) => $"""
        CASE WHEN i.media_type='MODEL' AND json_valid(md.metadata_json) THEN
        CASE WHEN json_type(md.metadata_json,'$.{key}')='integer' THEN json_extract(md.metadata_json,'$.{key}') END END
        """;

    private static string Taxonomy(InsightMetric metric) => metric switch
    {
        InsightMetric.Tags or InsightMetric.Unused or InsightMetric.SingleUse => """
            SELECT t.tag_id id,t.name,count(p.profile_id) score,NULL owner FROM tags t
            LEFT JOIN profile_tags a ON a.tag_id=t.tag_id LEFT JOIN people p ON p.profile_id=a.profile_id GROUP BY t.tag_id
            """ + (metric == InsightMetric.Tags ? "" : metric == InsightMetric.Unused ? " HAVING count(p.profile_id)=0" : " HAVING count(p.profile_id)=1"),
        InsightMetric.Categories => """
            SELECT c.category_id id,c.name,count(p.profile_id) score,NULL owner
            FROM categories c LEFT JOIN people p ON p.category_id=c.category_id GROUP BY c.category_id
            """,
        InsightMetric.CategoryMedia or InsightMetric.CategorySize => $"""
            SELECT c.category_id id,c.name,{(metric == InsightMetric.CategoryMedia ? "count(i.media_id)" : "sum(i.byte_length)")} score,NULL owner
            FROM categories c LEFT JOIN people p ON p.category_id=c.category_id
            LEFT JOIN items i ON i.profile_id=p.profile_id GROUP BY c.category_id
            """,
        InsightMetric.Uncategorized or InsightMetric.Untagged =>
            "SELECT p.profile_id id,p.label name,1 score,NULL owner FROM people p WHERE " +
            (metric == InsightMetric.Uncategorized ? "p.category_id IS NULL" : "NOT EXISTS (SELECT 1 FROM profile_tags t WHERE t.profile_id=p.profile_id)"),
        // Bound the quadratic dimension before generating pairs.
        InsightMetric.Pairs => """
            WITH popular AS (SELECT tag_id FROM profile_tags JOIN people USING(profile_id)
                GROUP BY tag_id ORDER BY count(*) DESC,tag_id LIMIT 50),
            links AS (SELECT profile_id,tag_id FROM profile_tags JOIN people USING(profile_id) JOIN popular USING(tag_id))
            SELECT a.tag_id id,t.name||' + '||u.name name,count(*) score,b.tag_id owner
            FROM links a JOIN links b ON b.profile_id=a.profile_id AND b.tag_id>a.tag_id
            JOIN tags t ON a.tag_id=t.tag_id JOIN tags u ON b.tag_id=u.tag_id GROUP BY a.tag_id,b.tag_id
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(metric))
    };

    private static string Timeline(InsightFilter f)
    {
        var pattern = f.Metric switch { InsightMetric.Years => "%Y", InsightMetric.Days => "%Y-%m-%d", _ => "%Y-%m" };
        var order = f.Tab == InsightTab.Overview ? "bucket DESC" : $"(images+videos+models) {(f.Ascending ? "ASC" : "DESC")},bucket DESC";
        return $"""
            {Source(f, ownerFirst: f.Tab == InsightTab.Overview)}, events AS (
                SELECT created_at_ms stamp,'PROFILE' kind,NULL bytes FROM people WHERE 1=1{Period("created_at_ms", f)}
                UNION ALL SELECT added_to_library_at_ms,media_type,byte_length FROM items WHERE added_to_library_at_ms IS NOT NULL
            ), buckets AS (
                SELECT strftime('{pattern}',stamp/1000.0,'unixepoch','localtime') bucket,
                    sum(kind='PROFILE') profiles,sum(kind='IMAGE') images,sum(kind='VIDEO') videos,sum(kind='MODEL') models,sum(bytes) bytes
                FROM events GROUP BY bucket
            )
            SELECT bucket,profiles,images,videos,models,bytes,sum(bytes) OVER(ORDER BY bucket)
            FROM buckets WHERE bucket IS NOT NULL ORDER BY {order} LIMIT $limit
            """;
    }

    private static SqliteCommand Query(SqliteConnection connection, InsightFilter f, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$limit", Math.Clamp(f.Limit, 1, 100));
        if (f.Category != null) command.Parameters.AddWithValue("$category", f.Category);
        if (f.Tag != null) command.Parameters.AddWithValue("$tag", f.Tag);
        if (f.Type != null) command.Parameters.AddWithValue("$type", f.Type);
        if (f.From is long start) command.Parameters.AddWithValue("$from", start);
        if (f.Until is long end) command.Parameters.AddWithValue("$until", end);
        return command;
    }

    private async Task<List<InsightRow>> ReadRankAsync(SqliteConnection db, InsightFilter filter, CancellationToken ct, bool ownerFirst = false)
    {
        using var command = Query(db, filter, Ranking(filter, ownerFirst));
        var rows = new List<InsightRow>();
        using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        }
        return rows;
    }

    private async Task<List<InsightRow>> WithArtworkAsync(SqliteConnection db, InsightTab tab, List<InsightRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0 || tab == InsightTab.Taxonomy) return rows;
        var resources = new MediaAssetResourceAuthority(catalog);
        if (tab == InsightTab.Profiles)
        {
            // Several Overview records can belong to the same Profile. Resolve only its cover.
            var ids = rows.Select(r => DbGuid.Parse(r.Id)).Distinct().ToArray();
            var art = await catalog.MediaAssetReads.GetPublicProfileArtworkAsync(ids, ct).ConfigureAwait(false);
            var covers = new Dictionary<Guid, string?>(art.Count);
            foreach (var (id, artwork) in art)
            {
                ct.ThrowIfCancellationRequested();
                covers[id] = resources.ResolveArtworkAsset(artwork.Cover).PhysicalPath;
            }
            for (int index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                if (covers.GetValueOrDefault(DbGuid.Parse(row.Id)) is { } path)
                    rows[index] = row with { Artwork = path };
            }
            return rows;
        }

        using var thumbnails = db.CreateCommand();
        foreach (var row in rows) thumbnails.Parameters.AddWithValue($"$m{thumbnails.Parameters.Count}", row.Id);
        var keys = string.Join(",", thumbnails.Parameters.Cast<SqliteParameter>().Select(p => p.ParameterName));
        thumbnails.CommandText = $"""
            SELECT aa.media_id,aa.media_asset_id,aa.relative_path,aa.byte_length
            FROM media_assets aa JOIN media m USING(media_id)
            WHERE aa.media_id IN ({keys}) AND aa.role='THUMBNAIL' AND aa.state='READY' AND m.state='ACTIVE'
            AND EXISTS (SELECT 1 FROM profile_media pm JOIN profiles p USING(profile_id) WHERE pm.media_id=m.media_id
                AND pm.publication_import_unit_id IS NULL AND p.visibility='PUBLISHED' AND p.trashed_at_ms IS NULL)
            """;
        var paths = new Dictionary<string,string?>();
        using var assets = await thumbnails.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await assets.ReadAsync(ct).ConfigureAwait(false))
            paths[assets.GetString(0)] = resources.ResolveArtworkAsset(new(DbGuid.Parse(assets.GetString(1)), assets.GetString(2), assets.GetInt64(3))).PhysicalPath;
        return rows.Select(r => r with { Artwork = paths.GetValueOrDefault(r.Id) }).ToList();
    }

    public async Task<InsightResult> ReadAsync(InsightFilter f, CancellationToken ct)
    {
        await using var db = await catalog.OpenConnectionAsync(ct).ConfigureAwait(false);
        // SQLite may spend most of a ranking request inside the first step.
        using var cancel = ct.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        var totals = new InsightTotals(0,0,0,0,null,null,0,0,0);
        var records = new Dictionary<InsightMetric,InsightRow>();
        var periods = new List<InsightPeriod>();
        List<InsightRow> rows = [];
        if (f.Tab == InsightTab.Overview)
        {
            // Aggregate owned media once. Only the small per-profile result is reused for records.
            using var command = Query(db, f, $"""
                {Source(f, ownerFirst: true)}, owned AS MATERIALIZED (
                    SELECT i.profile_id id, count(*) amount,
                           count(*) FILTER(WHERE i.media_type='IMAGE') images,
                           count(*) FILTER(WHERE i.media_type='VIDEO') videos,
                           count(*) FILTER(WHERE i.media_type='MODEL') models,
                           sum(i.byte_length) bytes, sum(md.duration_ms) duration,
                           count(*) FILTER(WHERE i.is_favorite=1) favorites
                    FROM items i LEFT JOIN media_metadata md ON i.media_type='VIDEO' AND md.media_id=i.media_id
                    GROUP BY i.profile_id
                ), summary AS (
                    SELECT (SELECT count(*) FROM people),coalesce(sum(images),0),coalesce(sum(videos),0),coalesce(sum(models),0),
                        sum(bytes),sum(duration),coalesce(sum(favorites),0),(SELECT count(*) FROM tags),
                        (SELECT count(*) FROM people WHERE is_favorite=1)
                    FROM owned
                ), candidates AS (
                    SELECT o.*,p.label name FROM owned o JOIN people p ON p.profile_id=o.id
                ), best AS (
                    SELECT * FROM ({Winner("amount", InsightMetric.Count)})
                    UNION ALL SELECT * FROM ({Winner("videos", InsightMetric.Videos)})
                    UNION ALL SELECT * FROM ({Winner("bytes", InsightMetric.Size)})
                )
                SELECT summary.*,best.* FROM summary LEFT JOIN best ON true ORDER BY best.metric
                """);
            var profileKeys = new List<InsightMetric>(4);
            var groups = new Dictionary<InsightTab, List<InsightMetric>> { [InsightTab.Profiles] = profileKeys };
            using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    totals = new(reader.GetInt64(0),reader.GetInt64(1),reader.GetInt64(2),reader.GetInt64(3),
                        Optional(reader,4),Optional(reader,5),reader.GetInt64(6),reader.GetInt64(7),reader.GetInt64(8));
                    if (reader.IsDBNull(9)) continue;
                    var metric = (InsightMetric)reader.GetInt32(9);
                    records.Add(metric, new(reader.GetString(10),reader.GetString(11),reader.GetInt64(12)));
                    profileKeys.Add(metric);
                }
            }
            static string Winner(string field, InsightMetric metric) => $"""
                SELECT {(int)metric} metric,id,name,{field} score FROM candidates WHERE {field}>0
                ORDER BY score DESC,name COLLATE NOCASE,id LIMIT 1
                """;
            foreach (var metric in new[] { InsightMetric.Duration, InsightMetric.Pixels, InsightMetric.Created, InsightMetric.Tags })
            {
                ct.ThrowIfCancellationRequested();
                var tab = metric switch
                {
                    InsightMetric.Duration or InsightMetric.Pixels => InsightTab.Media,
                    InsightMetric.Tags => InsightTab.Taxonomy,
                    _ => InsightTab.Profiles
                };
                var query = new InsightFilter(tab, metric, 1, metric == InsightMetric.Created,
                    Type: metric switch { InsightMetric.Pixels => "IMAGE", InsightMetric.Duration => "VIDEO", _ => null });
                if ((await ReadRankAsync(db, query, ct, ownerFirst: true).ConfigureAwait(false)).FirstOrDefault() is { } record
                    && (metric == InsightMetric.Created || record.Value > 0))
                {
                    records.Add(metric, record);
                    if (!groups.TryGetValue(tab, out var keys)) groups[tab] = keys = [];
                    keys.Add(metric);
                }
            }
            foreach (var (tab, keys) in groups)
            {
                var batch = await WithArtworkAsync(db, tab, keys.Select(key => records[key]).ToList(), ct).ConfigureAwait(false);
                for (int i = 0; i < keys.Count; i++) records[keys[i]] = batch[i];
            }
        }
        if (f.Tab is InsightTab.Overview or InsightTab.Timeline)
        {
            using var command = Query(db, f, Timeline(f));
            using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                periods.Add(new(reader.GetString(0),reader.GetInt64(1),reader.GetInt64(2),reader.GetInt64(3),
                    reader.GetInt64(4),Optional(reader,5),Optional(reader,6)));
        }
        else
        {
            rows = await ReadRankAsync(db, f, ct).ConfigureAwait(false);
            rows = await WithArtworkAsync(db, f.Tab, rows, ct).ConfigureAwait(false);
            if (f.Tab == InsightTab.Taxonomy && f.Metric is InsightMetric.Tags or InsightMetric.Categories or InsightMetric.Pairs or InsightMetric.SingleUse)
            {
                using var count = Query(db,f,Source(f) + " SELECT count(*) FROM people");
                totals = totals with { Profiles = (long)(await count.ExecuteScalarAsync(ct).ConfigureAwait(false))! };
            }
        }
        return new(rows, totals, periods, records);
    }

    private static long? Optional(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetInt64(index);
}
