using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using UIMaps.Protocol.V3;

namespace UIMaps.Map.Core;

public sealed record StoredRevisionState(string WireSha256, string SessionRef, bool Ready, bool Archived);

public sealed partial class UiMapStore
{
    // This is a physical wire fingerprint. The caller must already hold an independently
    // validated canonical revision and compare the fingerprint of exactly those admitted bytes.
    // A null result requests the ordinary full validation for imported, ambiguous or retained variants.
    public StoredRevisionState? ReadStoredRevisionState(string reference, string? retainedDraft, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(reference)) throw new ArgumentException("An exact revision is required.", nameof(reference));
        lock (_gate)
        {
            using var connection = Open();
            using var stamp = connection.CreateCommand();
            stamp.CommandText = "PRAGMA data_version";
            var before = (long)stamp.ExecuteScalar()!;
            using var transaction = connection.BeginTransaction(deferred: true);
            using var query = connection.CreateCommand();
            query.Transaction = transaction;
            query.CommandText = "SELECT payload FROM sessions ORDER BY updated_at DESC, session_ref";
            MappingSessionDescriptor? selected = null;
            using (var sessions = query.ExecuteReader())
            {
                while (sessions.Read())
                {
                    token.ThrowIfCancellationRequested();
                    var session = MappingSessionDescriptor.Parser.ParseFrom((byte[])sessions[0]);
                    if (session.PublishedMapRevisionRef != reference &&
                        (retainedDraft is null || session.MapDraftRef != retainedDraft)) continue;
                    if (selected != null || session.PublishedMapRevisionRef != reference ||
                        retainedDraft != null && session.MapDraftRef != retainedDraft) return null;
                    selected = session;
                }
            }
            if (selected?.Target is null || string.IsNullOrEmpty(selected.MappingSessionRef)) return null;
            query.CommandText = "SELECT rowid FROM revisions WHERE revision_ref=$revision";
            query.Parameters.AddWithValue("$revision", reference);
            if (query.ExecuteScalar() is not long row) return null;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var blob = new SqliteBlob(connection, "revisions", "payload", row, readOnly: true))
            {
                var buffer = new byte[128 * 1024];
                int count;
                while ((count = blob.Read(buffer)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    hash.AppendData(buffer.AsSpan(0, count));
                }
            }
            query.CommandText = "SELECT count(*) FROM archived_library_entries WHERE subject_ref=$session";
            query.Parameters.Clear();
            query.Parameters.AddWithValue("$session", selected.MappingSessionRef);
            var archived = (long)query.ExecuteScalar()! != 0;
            query.CommandText = "SELECT revision_ref FROM ready_map_selections WHERE application_ref=$app AND application_version=$version";
            query.Parameters.Clear();
            query.Parameters.AddWithValue("$app", selected.Target.ApplicationRef);
            query.Parameters.AddWithValue("$version", selected.Target.ApplicationVersion?.Trim() ?? "");
            bool ready = query.ExecuteScalar() as string == reference && !archived;
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            if ((long)stamp.ExecuteScalar()! != before)
                throw new IOException("The map database changed during the revision-state read.");
            return new(Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), selected.MappingSessionRef, ready, archived);
        }
    }
}
