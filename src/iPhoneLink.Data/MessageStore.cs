using iPhoneLink.Core.Pbap;
using Microsoft.Data.Sqlite;

namespace iPhoneLink.Data;

public enum MessageStatus
{
    Received = 0,
    Queued = 1,
    Sending = 2,
    /// <summary>The phone accepted the message.</summary>
    Sent = 3,
    /// <summary>Definitely not sent.</summary>
    Failed = 4,
    /// <summary>The link broke while sending, so the phone may or may not have sent it.</summary>
    Uncertain = 5
}

public sealed record StoredMessage(long Id, string Conversation, string Address, string? Name, string Text, DateTimeOffset Time, MessageStatus Status)
{
    public bool IsOutgoing => Status != MessageStatus.Received;
}

public sealed record Conversation(string Key, string Address, string Title, string LastText, DateTimeOffset? Time, int Unread, string Draft, byte[]? Photo, bool Pinned);

public sealed record ContactEntry(string Key, string Number, string Name);

/// <summary>Encrypted local storage. Safe to use from several threads.</summary>
public sealed class MessageStore : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly Lock _lock = new();
    private string? _region;

    public MessageStore(string path, string password)
    {
        SQLitePCL.Batteries_V2.Init();
        _db = new(new SqliteConnectionStringBuilder { DataSource = path, Password = password, Pooling = false }.ToString());
        _db.Open();
        _db.CreateFunction("contains_ci", (string? text, string? part) =>
            text is not null && part is not null && text.Contains(part, StringComparison.CurrentCultureIgnoreCase));
        Execute("""
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            CREATE TABLE IF NOT EXISTS messages(
                id INTEGER PRIMARY KEY, conversation TEXT NOT NULL, address TEXT NOT NULL, name TEXT, text TEXT NOT NULL,
                time INTEGER NOT NULL, status INTEGER NOT NULL, unread INTEGER NOT NULL, dedupe TEXT UNIQUE);
            CREATE INDEX IF NOT EXISTS ix_messages ON messages(conversation, time, id);
            CREATE TABLE IF NOT EXISTS contacts(key TEXT NOT NULL, number TEXT NOT NULL, name TEXT NOT NULL, photo BLOB);
            CREATE INDEX IF NOT EXISTS ix_contacts ON contacts(key);
            CREATE TABLE IF NOT EXISTS drafts(conversation TEXT PRIMARY KEY, address TEXT NOT NULL, text TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS pins(conversation TEXT PRIMARY KEY, address TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            """);
        // Added after the first version: 1 = read here, but the phone has not been told yet.
        if (Scalar("SELECT 1 FROM pragma_table_info('messages') WHERE name = 'tell_phone'") is null)
            Execute("ALTER TABLE messages ADD COLUMN tell_phone INTEGER NOT NULL DEFAULT 0");
        // A message that was being sent when the app died may have gone out, so it is never resent automatically.
        Execute("UPDATE messages SET status = 5 WHERE status = 2");
        _region = GetMeta("region");
    }

    /// <summary>The conversation an address belongs to.</summary>
    public string KeyFor(string address) => PhoneAddress.Normalize(address, _region);

    /// <summary>Returns the stored message, or null if it is already known.</summary>
    public StoredMessage? AddIncoming(string address, string? name, string text, DateTimeOffset time, bool isRead, string dedupe)
    {
        lock (_lock)
        {
            var key = KeyFor(address);
            using var c = Command("""
                INSERT INTO messages(conversation, address, name, text, time, status, unread, dedupe)
                VALUES($key, $address, $name, $text, $time, 0, $unread, $dedupe) ON CONFLICT(dedupe) DO NOTHING RETURNING id
                """, ("$key", key), ("$address", address), ("$name", name), ("$text", text),
                ("$time", time.ToUnixTimeMilliseconds()), ("$unread", isRead ? 0 : 1), ("$dedupe", dedupe));
            return c.ExecuteScalar() is long id ? new(id, key, address, name, text, time, MessageStatus.Received) : null;
        }
    }

    public bool IsKnown(string dedupe) => Scalar("SELECT 1 FROM messages WHERE dedupe = $d", ("$d", dedupe)) is not null;

    /// <summary>Queues a message and removes its draft in one transaction, so the text always exists in one of the places.</summary>
    public StoredMessage Queue(string address, string text)
    {
        lock (_lock)
        {
            var key = KeyFor(address);
            var now = DateTimeOffset.Now;
            using var transaction = _db.BeginTransaction();
            using var c = Command("""
                INSERT INTO messages(conversation, address, text, time, status, unread) VALUES($key, $address, $text, $time, 1, 0) RETURNING id
                """, ("$key", key), ("$address", address), ("$text", text), ("$time", now.ToUnixTimeMilliseconds()));
            var id = (long)c.ExecuteScalar()!;
            Execute("DELETE FROM drafts WHERE conversation = $key", ("$key", key));
            transaction.Commit();
            return new(id, key, address, null, text, now, MessageStatus.Queued);
        }
    }

    public StoredMessage? NextQueued()
    {
        lock (_lock) return ReadMessages("WHERE status = 1 ORDER BY time, id LIMIT 1").FirstOrDefault();
    }

    public void SetStatus(long id, MessageStatus status) =>
        Execute("UPDATE messages SET status = $s WHERE id = $id", ("$s", (int)status), ("$id", id));

    /// <summary>Puts a failed or uncertain message back in the queue. Only called when the user asks for it.</summary>
    public void Retry(long id) =>
        Execute("UPDATE messages SET status = 1, time = $t WHERE id = $id AND status IN (4, 5)",
            ("$t", DateTimeOffset.Now.ToUnixTimeMilliseconds()), ("$id", id));

    /// <summary>The newest messages, going further back if the search text occurs in older ones.</summary>
    public IReadOnlyList<StoredMessage> GetMessages(string conversation, string search = "")
    {
        lock (_lock)
        {
            var count = search == "" ? 0 : Convert.ToInt32(Scalar("""
                SELECT COUNT(*) FROM messages WHERE conversation = $key AND time >=
                    (SELECT MIN(time) FROM messages WHERE conversation = $key AND contains_ci(text, $search))
                """, ("$key", conversation), ("$search", search)));
            var list = ReadMessages("WHERE conversation = $key ORDER BY time DESC, id DESC LIMIT $max",
                ("$key", conversation), ("$max", Math.Max(count + 20, 1000))); // with a little of what came before the oldest hit
            list.Reverse();
            return list;
        }
    }

    /// <summary>Returns true if something was unread, so the phone should be told.</summary>
    public bool MarkRead(string conversation)
    {
        lock (_lock)
        {
            using var c = Command("UPDATE messages SET unread = 0, tell_phone = 1 WHERE conversation = $key AND unread = 1", ("$key", conversation));
            return c.ExecuteNonQuery() > 0;
        }
    }

    public bool ShouldTellPhone(string dedupe) =>
        Scalar("SELECT 1 FROM messages WHERE dedupe = $d AND tell_phone = 1", ("$d", dedupe)) is not null;

    public void PhoneTold(string dedupe) => Execute("UPDATE messages SET tell_phone = 0 WHERE dedupe = $d", ("$d", dedupe));

    /// <summary>Marks one message as read after it was read on the phone. Returns true if it was unread here.</summary>
    public bool MarkReadOnPhone(string dedupe) =>
        Scalar("UPDATE messages SET unread = 0 WHERE dedupe = $d AND unread = 1 RETURNING id", ("$d", dedupe)) is not null;

    public int CountUnread() => Convert.ToInt32(Scalar("SELECT COUNT(*) FROM messages WHERE unread = 1"));

    public void SaveDraft(string address, string text)
    {
        var key = KeyFor(address);
        if (text.Length == 0) Execute("DELETE FROM drafts WHERE conversation = $key", ("$key", key));
        else Execute("INSERT INTO drafts VALUES($key, $address, $text) ON CONFLICT(conversation) DO UPDATE SET text = $text",
            ("$key", key), ("$address", address), ("$text", text));
    }

    public string GetDraft(string conversation) =>
        Scalar("SELECT text FROM drafts WHERE conversation = $key", ("$key", conversation)) as string ?? "";

    /// <summary>Pinned conversations stay at the top, sorted by name.</summary>
    public void SetPinned(string address, bool pinned)
    {
        var key = KeyFor(address);
        if (pinned) Execute("INSERT INTO pins(conversation, address) VALUES($key, $address) ON CONFLICT(conversation) DO NOTHING",
            ("$key", key), ("$address", address));
        else Execute("DELETE FROM pins WHERE conversation = $key", ("$key", key));
    }

    public bool IsPinned(string conversation) => Scalar("SELECT 1 FROM pins WHERE conversation = $key", ("$key", conversation)) is not null;

    /// <summary>Pinned conversations first by name, then the others newest first, including those that only have a draft or a pin.</summary>
    public IReadOnlyList<Conversation> GetConversations(string search = "")
    {
        lock (_lock)
        {
            using var c = Command("""
                WITH latest AS (
                    SELECT *, ROW_NUMBER() OVER (PARTITION BY conversation ORDER BY time DESC, id DESC) AS n,
                           SUM(unread) OVER (PARTITION BY conversation) AS unread_count,
                           MAX(name) OVER (PARTITION BY conversation) AS any_name
                    FROM messages),
                rows AS (
                    SELECT conversation AS key, address, any_name, text, time, unread_count FROM latest WHERE n = 1
                    UNION ALL
                    SELECT conversation, address, NULL, '', NULL, 0 FROM drafts
                    WHERE conversation NOT IN (SELECT conversation FROM messages)
                    UNION ALL
                    SELECT conversation, address, NULL, '', NULL, 0 FROM pins
                    WHERE conversation NOT IN (SELECT conversation FROM messages UNION SELECT conversation FROM drafts)),
                titled AS (
                    SELECT r.*, COALESCE((SELECT name FROM contacts WHERE key = r.key AND name <> '' LIMIT 1), NULLIF(r.any_name, ''), r.address) AS title,
                           COALESCE((SELECT text FROM drafts WHERE conversation = r.key), '') AS draft,
                           (SELECT photo FROM contacts WHERE key = r.key AND photo IS NOT NULL LIMIT 1) AS photo,
                           EXISTS (SELECT 1 FROM pins WHERE conversation = r.key) AS pinned
                    FROM rows r)
                SELECT key, address, title, text, time, unread_count, draft, photo, pinned FROM titled
                WHERE $search = '' OR contains_ci(title, $search) OR contains_ci(address, $search)
                   OR EXISTS (SELECT 1 FROM messages m WHERE m.conversation = titled.key AND contains_ci(m.text, $search))
                ORDER BY time IS NULL DESC, time DESC
                """, ("$search", search.Trim()));
            using var r = c.ExecuteReader();
            var list = new List<Conversation>();
            while (r.Read())
                list.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                    r.IsDBNull(4) ? null : ToTime(r.GetInt64(4)), r.GetInt32(5), r.GetString(6),
                    r.IsDBNull(7) ? null : r.GetFieldValue<byte[]>(7), r.GetBoolean(8)));
            // Sorted here because SQLite does not know the order of Danish letters.
            return [.. list.Where(x => x.Pinned).OrderBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase), .. list.Where(x => !x.Pinned)];
        }
    }

    public void ReplaceContacts(IEnumerable<Contact> contacts)
    {
        // Normalising hundreds of numbers is slow, so it happens outside the lock.
        var all = contacts.ToList();
        if (PhoneAddress.GuessRegion(all.SelectMany(c => c.PhoneNumbers)) is { } region && region != _region) ChangeRegion(region);
        var rows = all.SelectMany(c => c.PhoneNumbers.Concat(c.Emails)
            .Select(a => (Key: KeyFor(a), Address: a, c.Name, c.Photo))).ToList();
        lock (_lock)
        {
            using var transaction = _db.BeginTransaction();
            Execute("DELETE FROM contacts");
            foreach (var row in rows)
                Execute("INSERT INTO contacts VALUES($key, $number, $name, $photo)",
                    ("$key", row.Key), ("$number", row.Address), ("$name", row.Name), ("$photo", row.Photo));
            transaction.Commit();
        }
    }

    /// <summary>Moves existing messages, drafts and pins to the keys they get with the right country.</summary>
    private void ChangeRegion(string region)
    {
        lock (_lock)
        {
            _region = region;
            using var transaction = _db.BeginTransaction();
            foreach (var table in new[] { "messages", "drafts", "pins" })
            {
                var addresses = new List<string>();
                using (var c = Command($"SELECT DISTINCT address FROM {table}"))
                using (var r = c.ExecuteReader())
                    while (r.Read()) addresses.Add(r.GetString(0));
                // OR IGNORE: if both spellings have a draft, neither is overwritten.
                foreach (var address in addresses)
                    Execute($"UPDATE OR IGNORE {table} SET conversation = $key WHERE address = $address", ("$key", KeyFor(address)), ("$address", address));
                // Two spellings of one person were both pinned: keep one.
                if (table == "pins")
                    foreach (var address in addresses)
                        Execute("DELETE FROM pins WHERE address = $address AND conversation <> $key", ("$key", KeyFor(address)), ("$address", address));
            }
            SetMeta("region", region);
            transaction.Commit();
        }
    }

    public IReadOnlyList<ContactEntry> FindContacts(string search, int max = 8)
    {
        lock (_lock)
        {
            using var c = Command("""
                SELECT key, number, name FROM contacts
                WHERE contains_ci(name, $s) OR contains_ci(REPLACE(number, ' ', ''), REPLACE($s, ' ', '')) OR contains_ci(key, REPLACE($s, ' ', ''))
                GROUP BY key, name ORDER BY name COLLATE NOCASE LIMIT $max
                """, ("$s", search.Trim()), ("$max", max));
            using var r = c.ExecuteReader();
            var list = new List<ContactEntry>();
            while (r.Read()) list.Add(new(r.GetString(0), r.GetString(1), r.GetString(2)));
            return list;
        }
    }

    public string GetTitle(string address)
    {
        var key = KeyFor(address);
        return Scalar("SELECT name FROM contacts WHERE key = $key AND name <> '' LIMIT 1", ("$key", key)) as string
            ?? Scalar("SELECT name FROM messages WHERE conversation = $key AND name <> '' LIMIT 1", ("$key", key)) as string
            ?? address;
    }

    public byte[]? GetPhoto(string conversation) =>
        Scalar("SELECT photo FROM contacts WHERE key = $key AND photo IS NOT NULL LIMIT 1", ("$key", conversation)) as byte[];

    public string? GetMeta(string key) => Scalar("SELECT value FROM meta WHERE key = $key", ("$key", key)) as string;

    public void SetMeta(string key, string value) =>
        Execute("INSERT INTO meta VALUES($key, $value) ON CONFLICT(key) DO UPDATE SET value = $value", ("$key", key), ("$value", value));

    private List<StoredMessage> ReadMessages(string where, params (string, object?)[] parameters)
    {
        using var c = Command("SELECT id, conversation, address, name, text, time, status FROM messages " + where, parameters);
        using var r = c.ExecuteReader();
        var list = new List<StoredMessage>();
        while (r.Read())
            list.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                r.GetString(4), ToTime(r.GetInt64(5)), (MessageStatus)r.GetInt32(6)));
        return list;
    }

    private static DateTimeOffset ToTime(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime();

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
    {
        var command = _db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private void Execute(string sql, params (string, object?)[] parameters)
    {
        lock (_lock)
        {
            using var command = Command(sql, parameters);
            command.ExecuteNonQuery();
        }
    }

    private object? Scalar(string sql, params (string, object?)[] parameters)
    {
        lock (_lock)
        {
            using var command = Command(sql, parameters);
            return command.ExecuteScalar();
        }
    }

    public void Dispose()
    {
        lock (_lock) _db.Dispose();
    }
}
