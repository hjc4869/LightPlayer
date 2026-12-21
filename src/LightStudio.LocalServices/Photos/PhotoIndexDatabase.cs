using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using LightStudio.MediaLibraryCore.Database;
using LightStudio.MediaLibraryCore.Tools;

namespace LightStudio.LocalServices.Photos;

internal sealed class PhotoIndexDatabase : IAsyncDisposable
{
    private readonly IAsyncSqliteConnection connection;
    private readonly SemaphoreSlim sync = new(1, 1);
    private bool initialized;
    private string? activeModelId;
    private int embeddingDimensions;
    private long modelGeneration = -1;

    internal PhotoIndexDatabase(string directory)
    {
        Directory.CreateDirectory(directory);
        SqliteDatabase.InitializeVectors ??= PhotoVectorExtension.Load;
        var path = Path.Combine(directory, "photo-v1.sqlite").Replace("\"", "\"\"");
        connection = SqliteDatabase.CreateConnection($"Data Source=\"{path}\";Pooling=False", vectors: true);
    }

    internal async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await sync.WaitAsync(cancellationToken).ConfigureAwait(false); try
        {
            if (initialized)
                return;
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                PRAGMA journal_mode={(OperatingSystem.IsBrowser() ? "DELETE" : "WAL")};
                PRAGMA synchronous={(OperatingSystem.IsBrowser() ? "FULL" : "NORMAL")};
                CREATE TABLE IF NOT EXISTS photos (
                    id INTEGER PRIMARY KEY,
                    path TEXT NOT NULL UNIQUE,
                    root TEXT NOT NULL,
                    file_name TEXT NOT NULL,
                    format TEXT NOT NULL,
                    size_bytes INTEGER NOT NULL,
                    modified_utc INTEGER NOT NULL,
                    created_utc INTEGER,
                    width INTEGER NOT NULL,
                    height INTEGER NOT NULL,
                    date_taken TEXT,
                    camera_make TEXT,
                    camera_model TEXT,
                    lens TEXT,
                    exposure_seconds REAL,
                    aperture REAL,
                    focal_length REAL,
                    iso INTEGER,
                    orientation INTEGER,
                    latitude REAL,
                    longitude REAL,
                    altitude REAL,
                    description TEXT,
                    artist TEXT,
                    copyright TEXT,
                    alt_text TEXT,
                    ocr_text TEXT,
                    ocr_language TEXT,
                    ocr_model TEXT,
                    model_id TEXT NOT NULL,
                    last_seen TEXT NOT NULL,
                    error TEXT
                );
                CREATE INDEX IF NOT EXISTS photos_root ON photos(root, last_seen);
                DROP INDEX IF EXISTS photos_date;
                CREATE TABLE IF NOT EXISTS photo_index_model (
                    id INTEGER PRIMARY KEY CHECK(id=1),
                    model_id TEXT NOT NULL,
                    dimensions INTEGER NOT NULL
                );
                """;
            await command.ExecuteNonQueryAsync(cancellationToken: cancellationToken);
            initialized = true;
        }
        finally { sync.Release(); }
    }

    internal async Task SetModelAsync(string modelId, int dimensions, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentOutOfRangeException.ThrowIfLessThan(dimensions, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(dimensions, 8192);
        await sync.WaitAsync(cancellationToken).ConfigureAwait(false); try
        {
            if (activeModelId == modelId && embeddingDimensions == dimensions && modelGeneration == connection.Generation)
                return;
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken: cancellationToken);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT count(*) FROM photo_index_model WHERE id=1 AND model_id=$model AND dimensions=$dimensions";
            command.Parameters.AddWithValue("$model", modelId);
            command.Parameters.AddWithValue("$dimensions", dimensions);
            if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken: cancellationToken)) == 0)
            {
                var createVectors = OperatingSystem.IsBrowser()
                    ? "CREATE TABLE photo_vectors(rowid INTEGER PRIMARY KEY, embedding BLOB NOT NULL);"
                    : $"CREATE VIRTUAL TABLE photo_vectors USING vec0(embedding float[{dimensions.ToString(CultureInfo.InvariantCulture)}] distance_metric=cosine);";
                command.CommandText = $"""
                    DROP TABLE IF EXISTS photo_vectors;
                    DELETE FROM photos;
                    DELETE FROM photo_index_model;
                    {createVectors}
                    INSERT INTO photo_index_model(id,model_id,dimensions) VALUES(1,$model,$dimensions);
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken: cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken: cancellationToken);
            activeModelId = modelId;
            embeddingDimensions = dimensions;
            modelGeneration = connection.Generation;
        }
        finally { sync.Release(); }
    }

    internal async Task<int> CountAsync(string modelId, CancellationToken cancellationToken = default)
    {
        await sync.WaitAsync(cancellationToken).ConfigureAwait(false); try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM photos WHERE model_id=$model AND error IS NULL";
            command.Parameters.AddWithValue("$model", modelId);
            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken: cancellationToken));
        }
        finally { sync.Release(); }
    }

    /// <summary>Loads the size and modification ticks of every photo indexed by the model, keyed by path.</summary>
    internal async Task<Dictionary<string, (long Size, long ModifiedTicks)>> GetIndexedFileStatesAsync(string modelId, CancellationToken cancellationToken = default)
    {
        await sync.WaitAsync(cancellationToken).ConfigureAwait(false); try
        {
            EnsureModel(modelId);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT path, size_bytes, modified_utc FROM photos WHERE model_id=$model AND error IS NULL";
            command.Parameters.AddWithValue("$model", modelId);
            var states = new Dictionary<string, (long Size, long ModifiedTicks)>(StringComparer.Ordinal);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken: cancellationToken);
            while (await reader.ReadAsync(cancellationToken: cancellationToken))
                states[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt64(2));
            return states;
        }
        finally { sync.Release(); }
    }

    /// <summary>Records unchanged photos as seen in this run and under their current root, in one transaction.</summary>
    internal async Task MarkUnchangedAsync(IReadOnlyList<PhotoMetadata> photos, string modelId, string run, CancellationToken cancellationToken = default)
    {
        await sync.WaitAsync(cancellationToken).ConfigureAwait(false); try
        {
            EnsureModel(modelId);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken: cancellationToken);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE photos SET last_seen=$run, root=$root
                WHERE path=$path AND size_bytes=$size AND modified_utc=$modified AND model_id=$model AND error IS NULL
                """;
            foreach (var photo in photos)
            {
                command.Parameters.AddWithValue("$run", run);
                command.Parameters.AddWithValue("$root", photo.Root);
                command.Parameters.AddWithValue("$path", photo.Path);
                command.Parameters.AddWithValue("$size", photo.SizeInBytes);
                command.Parameters.AddWithValue("$modified", photo.LastModifiedUtc.Ticks);
                command.Parameters.AddWithValue("$model", modelId);
                await command.ExecuteNonQueryAsync(cancellationToken: cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken: cancellationToken);
        }
        finally { sync.Release(); }
    }

    internal async Task UpsertAsync(PhotoMetadata photo, float[]? embedding, string modelId, string run, string? error, CancellationToken cancellationToken = default)
    {
        await sync.WaitAsync(cancellationToken).ConfigureAwait(false); try
        {
            EnsureModel(modelId);
            if (embedding is not null && embedding.Length != embeddingDimensions)
                throw new ArgumentException("The embedding dimensions do not match the active photo model.", nameof(embedding));
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken: cancellationToken);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO photos(path,root,file_name,format,size_bytes,modified_utc,created_utc,width,height,date_taken,
                    camera_make,camera_model,lens,exposure_seconds,aperture,focal_length,iso,orientation,
                    latitude,longitude,altitude,description,artist,copyright,model_id,last_seen,error)
                VALUES($path,$root,$name,$format,$size,$modified,$created,$width,$height,$date,
                    $make,$camera,$lens,$exposure,$aperture,$focal,$iso,$orientation,
                    $latitude,$longitude,$altitude,$description,$artist,$copyright,$model,$run,$error)
                ON CONFLICT(path) DO UPDATE SET root=excluded.root,file_name=excluded.file_name,format=excluded.format,
                    size_bytes=excluded.size_bytes,modified_utc=excluded.modified_utc,created_utc=excluded.created_utc,
                    width=excluded.width,height=excluded.height,date_taken=excluded.date_taken,camera_make=excluded.camera_make,
                    camera_model=excluded.camera_model,lens=excluded.lens,exposure_seconds=excluded.exposure_seconds,
                    aperture=excluded.aperture,focal_length=excluded.focal_length,iso=excluded.iso,orientation=excluded.orientation,
                    latitude=excluded.latitude,longitude=excluded.longitude,altitude=excluded.altitude,
                    description=excluded.description,artist=excluded.artist,copyright=excluded.copyright,
                    model_id=excluded.model_id,last_seen=excluded.last_seen,error=excluded.error
                RETURNING id
                """;
            Add("$path", photo.Path);
            Add("$root", photo.Root);
            Add("$name", photo.FileName);
            Add("$format", photo.Format);
            Add("$size", photo.SizeInBytes);
            Add("$modified", photo.LastModifiedUtc.Ticks);
            Add("$created", photo.CreatedUtc?.Ticks);
            Add("$width", photo.Width);
            Add("$height", photo.Height);
            Add("$date", photo.DateTaken);
            Add("$make", photo.CameraMake);
            Add("$camera", photo.CameraModel);
            Add("$lens", photo.Lens);
            Add("$exposure", photo.ExposureSeconds);
            Add("$aperture", photo.Aperture);
            Add("$focal", photo.FocalLength);
            Add("$iso", photo.Iso);
            Add("$orientation", photo.Orientation);
            Add("$latitude", photo.Latitude);
            Add("$longitude", photo.Longitude);
            Add("$altitude", photo.Altitude);
            Add("$description", photo.Description);
            Add("$artist", photo.Artist);
            Add("$copyright", photo.Copyright);
            Add("$model", embedding is null ? "" : modelId);
            Add("$run", run);
            Add("$error", error);
            var id = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken: cancellationToken));
            command.Parameters.Clear();
            command.CommandText = "DELETE FROM photo_vectors WHERE rowid=$id";
            Add("$id", id);
            await command.ExecuteNonQueryAsync(cancellationToken: cancellationToken);
            if (embedding is not null)
            {
                command.CommandText = "INSERT INTO photo_vectors(rowid,embedding) VALUES($id,$embedding)";
                Add("$embedding", MemoryMarshal.AsBytes(embedding.AsSpan()).ToArray());
                await command.ExecuteNonQueryAsync(cancellationToken: cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken: cancellationToken);

            void Add(string name, object? value) => command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        finally { sync.Release(); }
    }

    /// <summary>Removes the photos of a root that the run did not see, except those at or under <paramref name="retainedPaths"/>.</summary>
    internal async Task RemoveMissingAsync(string root, string run, IReadOnlyList<string> retainedPaths,
        CancellationToken cancellationToken = default)
    {
        await sync.WaitAsync(cancellationToken).ConfigureAwait(false); try
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken: cancellationToken);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.Parameters.AddWithValue("$root", root);
            command.Parameters.AddWithValue("$run", run);
            if (retainedPaths.Count == 0)
            {
                command.CommandText = """
                    DELETE FROM photo_vectors WHERE rowid IN (SELECT id FROM photos WHERE root=$root AND last_seen<>$run);
                    DELETE FROM photos WHERE root=$root AND last_seen<>$run;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken: cancellationToken);
            }
            else
            {
                command.CommandText = "SELECT id, path FROM photos WHERE root=$root AND last_seen<>$run";
                var missing = new List<long>();
                await using (var reader = await command.ExecuteReaderAsync(cancellationToken: cancellationToken))
                {
                    while (await reader.ReadAsync(cancellationToken: cancellationToken))
                    {
                        var path = reader.GetString(1);
                        if (!retainedPaths.Any(retained => path.IsSubPathOf(retained)))
                            missing.Add(reader.GetInt64(0));
                    }
                }
                command.Parameters.Clear();
                command.CommandText = "DELETE FROM photo_vectors WHERE rowid=$id; DELETE FROM photos WHERE id=$id;";
                foreach (var id in missing)
                {
                    command.Parameters.AddWithValue("$id", id);
                    await command.ExecuteNonQueryAsync(cancellationToken: cancellationToken);
                    command.Parameters.Clear();
                }
            }
            await transaction.CommitAsync(cancellationToken: cancellationToken);
        }
        finally { sync.Release(); }
    }

    internal async Task RemoveOtherRootsAsync(IReadOnlyList<string> roots, CancellationToken cancellationToken = default)
    {
        await sync.WaitAsync(cancellationToken).ConfigureAwait(false); try
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken: cancellationToken);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "CREATE TEMP TABLE IF NOT EXISTS active_photo_roots(path TEXT PRIMARY KEY); DELETE FROM active_photo_roots;";
            await command.ExecuteNonQueryAsync(cancellationToken: cancellationToken);
            command.CommandText = "INSERT OR IGNORE INTO active_photo_roots VALUES($root)";
            foreach (var root in roots)
            {
                command.Parameters.AddWithValue("$root", root);
                await command.ExecuteNonQueryAsync(cancellationToken: cancellationToken);
            }
            command.Parameters.Clear();
            command.CommandText = """
                DELETE FROM photo_vectors WHERE rowid IN (SELECT id FROM photos WHERE root NOT IN (SELECT path FROM active_photo_roots));
                DELETE FROM photos WHERE root NOT IN (SELECT path FROM active_photo_roots);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken: cancellationToken);
            await transaction.CommitAsync(cancellationToken: cancellationToken);
        }
        finally { sync.Release(); }
    }

    /// <param name="minimumScore">The lowest cosine similarity to include, or null to rank every photo.</param>
    internal async Task<List<(long Id, double Score)>> RankAsync(float[] query, string modelId, IReadOnlyList<string> roots,
        double? minimumScore, Func<string, string, bool> includePath, CancellationToken cancellationToken)
    {
        if (roots.Count == 0)
            return [];
        await sync.WaitAsync(cancellationToken).ConfigureAwait(false); try
        {
            EnsureModel(modelId);
            if (query.Length != embeddingDimensions)
                throw new ArgumentException("The query dimensions do not match the active photo model.", nameof(query));
            await using var command = connection.CreateCommand();
            var rootParameters = new List<string>(roots.Count);
            for (var index = 0; index < roots.Count; index++)
            {
                var parameter = "$root" + index.ToString(CultureInfo.InvariantCulture);
                rootParameters.Add(parameter);
                command.Parameters.AddWithValue(parameter, roots[index]);
            }
            command.CommandText = $"""
                SELECT photo_vectors.rowid, vec_distance_cosine(embedding,$query) AS distance, photos.path, photos.root
                FROM photo_vectors JOIN photos ON photos.id=photo_vectors.rowid
                WHERE photos.model_id=$model AND photos.error IS NULL AND photos.root IN ({string.Join(",", rootParameters)})
                ORDER BY distance, photo_vectors.rowid LIMIT 100000
                """;
            var queryBytes = MemoryMarshal.AsBytes(query.AsSpan()).ToArray();
            command.Parameters.AddWithValue("$query", queryBytes);
            command.Parameters.AddWithValue("$model", modelId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken: cancellationToken);
            var result = new List<(long Id, double Score)>();
            while (await reader.ReadAsync(cancellationToken: cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var score = 1 - reader.GetDouble(1);
                if (score < minimumScore)
                    break;
                if (!includePath(reader.GetString(2), reader.GetString(3)))
                    continue;
                result.Add((reader.GetInt64(0), score));
            }
            return result;
        }
        finally { sync.Release(); }
    }

    internal async Task<IReadOnlyList<PhotoSearchMatch>> ReadPageAsync(List<(long Id, double Score)> ranked, int offset, int count, string modelId, CancellationToken cancellationToken = default)
    {
        await sync.WaitAsync(cancellationToken).ConfigureAwait(false); try
        {
            EnsureModel(modelId);
            var end = Math.Min(ranked.Count, offset + count);
            var result = new List<PhotoSearchMatch>(count);
            if (offset >= end)
                return result;
            await using var command = connection.CreateCommand();
            var idParameters = new List<string>(end - offset);
            for (var index = offset; index < end; index++)
            {
                var parameter = "$id" + (index - offset).ToString(CultureInfo.InvariantCulture);
                idParameters.Add(parameter);
                command.Parameters.AddWithValue(parameter, ranked[index].Id);
            }
            command.CommandText = $"""
                SELECT id,path,file_name,size_bytes,width,height,date_taken FROM photos
                WHERE id IN ({string.Join(",", idParameters)}) AND model_id=$model AND error IS NULL
                """;
            command.Parameters.AddWithValue("$model", modelId);
            var rows = new Dictionary<long, (string Path, string FileName, long Size, int Width, int Height, string? DateTaken)>(end - offset);
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken: cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken: cancellationToken))
                    rows[reader.GetInt64(0)] = (reader.GetString(1), reader.GetString(2), reader.GetInt64(3),
                        reader.GetInt32(4), reader.GetInt32(5), reader.IsDBNull(6) ? null : reader.GetString(6));
            }
            for (var index = offset; index < end; index++)
            {
                if (rows.TryGetValue(ranked[index].Id, out var row))
                    result.Add(new PhotoSearchMatch(row.Path, row.FileName, row.Size, row.Width, row.Height, row.DateTaken,
                        ranked[index].Score));
            }
            return result;
        }
        finally { sync.Release(); }
    }

    private void EnsureModel(string modelId)
    {
        if (modelId != activeModelId || modelGeneration != connection.Generation)
            throw new InvalidOperationException("The photo index belongs to a different model.");
    }

    public async ValueTask DisposeAsync()
    {
        await sync.WaitAsync().ConfigureAwait(false);
        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            sync.Release();
        }
    }
}