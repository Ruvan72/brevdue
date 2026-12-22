using System.Collections.Concurrent;
using System.Globalization;
using Brevdue.Core.Pbap;
using Microsoft.Data.Sqlite;

namespace Brevdue.Data;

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
    Uncertain = 5,
    /// <summary>Written on the phone itself.</summary>
    SentOnPhone = 6
}

/// <summary>A phone the app uses or has used. Device is the Bluetooth id, or empty until it is known which phone older messages came from.</summary>
public sealed record Phone(int Id, string Device, string Name, bool IsIPhone, bool InUse);

/// <param name="Sender">Who wrote it in a group; otherwise null, as it is the address.</param>
public sealed record StoredMessage(long Id, string Conversation, string Address, string? Name, string Text, DateTimeOffset Time, MessageStatus Status, string? Sender = null)
{
    public bool IsOutgoing => Status != MessageStatus.Received;
}

/// <param name="LastSender">The name of the person who wrote last in a group; otherwise empty.</param>
public sealed record Conversation(string Key, int Phone, string Address, string Title, string LastText, DateTimeOffset? Time, int Unread, string Draft, byte[]? Photo, bool Pinned, string LastSender);

public sealed record ContactEntry(string Key, string Number, string Name);

/// <summary>
/// Encrypted local storage. Safe to use from several threads.
/// A conversation belongs to one person or group on one phone; its key is "phone:person", such as "1:+4512345678".
/// </summary>
public sealed class MessageStore : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<int, string> _regions = []; // also read outside the lock
    private volatile int _first = FirstPhone;

    /// <summary>Everything from before the app could use several phones belongs to this one.</summary>
    private const int FirstPhone = 1;

    /// <summary>
    /// Opens the store, also when Windows does not let the app write to its file. That can be a moment's work by an antivirus program,
    /// or the file itself, which is then replaced by a copy the app may write to. Nothing is deleted before the copy has been opened.
    /// </summary>
    public static MessageStore Open(string path, string password)
    {
        // The PC was turned off just as the copy was about to take the file's place.
        if (!File.Exists(path) && File.Exists(CopyOf(path))) File.Move(CopyOf(path), path);
        for (var tries = 1; ; tries++)
            try
            {
                var store = new MessageStore(path, password);
                DeleteLeftovers(path);
                return store;
            }
            catch (SqliteException e) when (IsRefused(e) && tries < 8)
            {
                foreach (var file in FilesOf(path).Where(File.Exists)) ClearReadOnly(file);
                Thread.Sleep(500);
            }
            catch (SqliteException e) when (e.SqliteErrorCode == ReadOnly)
            {
                try { ReplaceWithCopy(path, password); }
                catch (Exception)
                {
                    if (File.Exists(path)) DeleteLeftovers(path);
                    throw;
                }
                return new(path, password); // what is left of the old file is deleted next time
            }
    }

    private static string CopyOf(string path) => path + ".copy";
    private static string OldOf(string path) => path + ".old";

    private static void DeleteLeftovers(string path)
    {
        foreach (var file in FilesOf(CopyOf(path)).Concat(FilesOf(OldOf(path))))
            try { File.Delete(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private const int Busy = 5, ReadOnly = 8, CannotOpen = 14;

    private static bool IsRefused(SqliteException e) => e.SqliteErrorCode is Busy or ReadOnly or CannotOpen;

    /// <summary>The newest messages can be in the second file. The third is made again by itself.</summary>
    private static string[] FilesOf(string path) => [path, path + "-wal", path + "-shm"];

    private static void ClearReadOnly(string file)
    {
        try { if (File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(file, FileAttributes.Normal); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void ReplaceWithCopy(string path, string password)
    {
        var (copy, old) = (CopyOf(path), OldOf(path));
        foreach (var file in FilesOf(copy)) File.Delete(file);
        // Read in full, so a copy of a copied file does not keep its rights.
        foreach (var suffix in new[] { "", "-wal" })
            if (File.Exists(path + suffix)) File.WriteAllBytes(copy + suffix, File.ReadAllBytes(path + suffix));
        new MessageStore(copy, password).Dispose(); // also moves the second file's content into the first
        if (File.Exists(copy + "-wal")) throw new IOException("The copy is not complete.");

        foreach (var file in FilesOf(old)) File.Delete(file);
        var moved = new List<string>();
        try
        {
            foreach (var suffix in new[] { "-shm", "-wal", "" })
                if (File.Exists(path + suffix))
                {
                    File.Move(path + suffix, old + suffix);
                    moved.Add(suffix);
                }
            File.Move(copy, path);
        }
        catch (Exception)
        {
            foreach (var suffix in moved) File.Move(old + suffix, path + suffix);
            throw;
        }
    }

    public MessageStore(string path, string password)
    {
        SQLitePCL.Batteries_V2.Init();
        _db = new(new SqliteConnectionStringBuilder { DataSource = path, Password = password, Pooling = false }.ToString());
        try { Prepare(path); }
        catch (Exception)
        {
            _db.Dispose(); // otherwise the file could not be replaced
            throw;
        }
    }

    private void Prepare(string path)
    {
        _db.Open();
        _db.CreateFunction("contains_ci", (string? text, string? part) =>
            text is not null && part is not null && text.Contains(part, StringComparison.CurrentCultureIgnoreCase));
        _db.CreateFunction("person", (string? conversation) => conversation?[(conversation.IndexOf(':') + 1)..], isDeterministic: true);
        _db.CreateFunction("phone_of", (string? conversation) => conversation is null ? 0 : PhoneOf(conversation), isDeterministic: true);
        _db.CreateFunction("group_title", (string? conversation, string? address) =>
            conversation is null || address is null ? null : GetGroupTitle(PhoneOf(conversation), address));
        Execute("PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;");
        var existed = Scalar("SELECT 1 FROM sqlite_master WHERE name = 'messages'") is not null;
        Execute("""
            CREATE TABLE IF NOT EXISTS messages(
                id INTEGER PRIMARY KEY, conversation TEXT NOT NULL, address TEXT NOT NULL, name TEXT, text TEXT NOT NULL,
                time INTEGER NOT NULL, status INTEGER NOT NULL, unread INTEGER NOT NULL, dedupe TEXT UNIQUE);
            CREATE INDEX IF NOT EXISTS ix_messages ON messages(conversation, time, id);
            CREATE TABLE IF NOT EXISTS contacts(key TEXT NOT NULL, number TEXT NOT NULL, name TEXT NOT NULL, photo BLOB);
            CREATE INDEX IF NOT EXISTS ix_contacts ON contacts(key);
            CREATE TABLE IF NOT EXISTS drafts(conversation TEXT PRIMARY KEY, address TEXT NOT NULL, text TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS pins(conversation TEXT PRIMARY KEY, address TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS phones(id INTEGER PRIMARY KEY, device TEXT NOT NULL, name TEXT NOT NULL, iphone INTEGER NOT NULL, in_use INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS groups(phone INTEGER NOT NULL, label TEXT NOT NULL, address TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS aliases(dedupe TEXT PRIMARY KEY, id INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS deleted(conversation TEXT NOT NULL, time INTEGER NOT NULL, hash TEXT NOT NULL);
            """);
        // Added after the first version: 1 = read here, but the phone has not been told yet.
        if (Scalar("SELECT 1 FROM pragma_table_info('messages') WHERE name = 'tell_phone'") is null)
            Execute("ALTER TABLE messages ADD COLUMN tell_phone INTEGER NOT NULL DEFAULT 0");
        if (Scalar("SELECT 1 FROM pragma_table_info('messages') WHERE name = 'sender'") is null)
            Execute("ALTER TABLE messages ADD COLUMN sender TEXT");
        const int currentVersion = 1;
        if (Convert.ToInt32(Scalar("PRAGMA user_version")) < currentVersion) AddPhones(existed ? path : null);
        // A message that was being sent when the app died may have gone out, so it is never resent automatically.
        Execute("UPDATE messages SET status = 5 WHERE status = 2");
        foreach (var phone in GetPhones())
            if (GetMeta($"region:{phone.Id}") is { } region) _regions[phone.Id] = region;
        if (GetMeta("first") is { } first) _first = int.Parse(first, CultureInfo.InvariantCulture);
        if (GetMeta("twins") is null) RemoveTwins();
    }

    /// <summary>Removes the second copies of received messages that came before <see cref="FindTwin"/> kept them out. Their keys are kept, so they are not added again.</summary>
    private void RemoveTwins()
    {
        lock (_lock)
        {
            using var transaction = _db.BeginTransaction();
            var kept = new Dictionary<string, List<StoredMessage>>();
            foreach (var message in ReadMessages("WHERE status = 0 ORDER BY id"))
            {
                var phone = PhoneOf(message.Conversation);
                if (!kept.TryGetValue(Plain(message.Text), out var same)) kept[Plain(message.Text)] = same = [];
                var twin = same.FirstOrDefault(m => IsTwin(phone, m, message.Sender ?? message.Address, message.Time));
                if (twin is null)
                {
                    same.Add(message);
                    continue;
                }
                // Read on the phone in either place means read.
                Execute("""
                    INSERT INTO aliases SELECT dedupe, $twin FROM messages WHERE id = $id AND dedupe IS NOT NULL ON CONFLICT(dedupe) DO NOTHING;
                    UPDATE messages SET unread = 0 WHERE id = $twin AND (SELECT unread FROM messages WHERE id = $id) = 0;
                    DELETE FROM messages WHERE id = $id;
                    """, ("$twin", twin.Id), ("$id", message.Id));
            }
            SetMeta("twins", "removed");
            transaction.Commit();
        }
    }

    /// <summary>Version 1: the app can use several phones. Everything from before belongs to the only phone there was.</summary>
    private void AddPhones(string? existing)
    {
        if (existing is not null)
        {
            // Copied first, so nothing can be lost if the change goes wrong.
            Execute("PRAGMA wal_checkpoint(TRUNCATE)");
            using var from = new FileStream(existing, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var to = File.Create(Path.Combine(Path.GetDirectoryName(existing)!, "messages-backup.db"));
            from.CopyTo(to);
        }
        lock (_lock)
        {
            using var transaction = _db.BeginTransaction();
            Execute("ALTER TABLE contacts ADD COLUMN phone INTEGER NOT NULL DEFAULT 1");
            if (existing is not null)
                Execute("""
                    INSERT INTO phones SELECT 1, COALESCE((SELECT value FROM meta WHERE key = 'phone'), ''), 'iPhone', 1, 1
                    WHERE EXISTS (SELECT 1 FROM messages) OR EXISTS (SELECT 1 FROM drafts) OR EXISTS (SELECT 1 FROM pins) OR EXISTS (SELECT 1 FROM meta WHERE key IN ('phone', 'imported'));
                    UPDATE messages SET conversation = '1:' || conversation, dedupe = '1:' || dedupe;
                    UPDATE drafts SET conversation = '1:' || conversation;
                    UPDATE pins SET conversation = '1:' || conversation;
                    UPDATE meta SET key = key || ':1' WHERE key IN ('imported', 'contacts', 'region');
                    DELETE FROM meta WHERE key = 'phone';
                    """);
            Execute("PRAGMA user_version = 1");
            transaction.Commit();
        }
    }

    // ---- Phones ----

    public IReadOnlyList<Phone> GetPhones()
    {
        lock (_lock)
        {
            using var c = Command("SELECT id, device, name, iphone, in_use FROM phones ORDER BY id");
            using var r = c.ExecuteReader();
            var list = new List<Phone>();
            while (r.Read()) list.Add(new(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetBoolean(4)));
            return list;
        }
    }

    /// <summary>Starts using a phone. A phone that was used before gets its conversations back.</summary>
    public Phone UsePhone(string device, string name, bool isIPhone)
    {
        lock (_lock)
        {
            var phones = GetPhones();
            var waiting = isIPhone ? phones.FirstOrDefault(p => p.Device == "") : null; // older messages always came from an iPhone
            var known = phones.FirstOrDefault(p => p.Device == device) ?? waiting;
            if (known is not null && waiting is not null && known != waiting) TakeOverFirst(known.Id); // seen to be an iPhone only now
            if (known is null)
            {
                var id = Convert.ToInt32(Scalar("""
                    INSERT INTO phones(id, device, name, iphone, in_use) VALUES(
                        MAX((SELECT COALESCE(MAX(id), 0) + 1 FROM phones), COALESCE((SELECT CAST(value AS INTEGER) FROM meta WHERE key = 'nextphone'), 1)),
                        $device, $name, $iphone, 1) RETURNING id
                    """,
                    ("$device", device), ("$name", name), ("$iphone", isIPhone ? 1 : 0)));
                // A good guess until the phone's own contacts are known, so numbers are spelled the same way from the start.
                if (_regions.Count > 0) SetRegion(id, _regions.MinBy(r => r.Key).Value);
                return new(id, device, name, isIPhone, true);
            }
            if (!known.InUse) SetMeta($"imported:{known.Id}", "0"); // what arrived in the meantime is history, not news
            Execute("UPDATE phones SET device = $device, name = CASE WHEN device = '' THEN $name ELSE name END, iphone = MAX(iphone, $iphone), in_use = 1 WHERE id = $id",
                ("$device", device), ("$name", name), ("$iphone", isIPhone ? 1 : 0), ("$id", known.Id));
            return GetPhones().First(p => p.Id == known.Id);
        }
    }

    /// <summary>Gives a phone everything that belongs to the first one, which then disappears.</summary>
    private void TakeOverFirst(int phone)
    {
        lock (_lock)
        {
            using var transaction = _db.BeginTransaction();
            // What both have is kept once. Two drafts to the same person become one, so no text is lost.
            Execute("""
                UPDATE OR IGNORE messages SET conversation = $id || ':' || person(conversation), dedupe = $id || ':' || person(dedupe) WHERE phone_of(conversation) = 1;
                DELETE FROM messages WHERE phone_of(conversation) = 1;
                UPDATE OR IGNORE aliases SET dedupe = $id || ':' || person(dedupe) WHERE phone_of(dedupe) = 1;
                DELETE FROM aliases WHERE phone_of(dedupe) = 1;
                INSERT INTO drafts SELECT $id || ':' || person(conversation), address, text FROM drafts WHERE phone_of(conversation) = 1
                    ON CONFLICT(conversation) DO UPDATE SET text = excluded.text || char(10) || text;
                DELETE FROM drafts WHERE phone_of(conversation) = 1;
                UPDATE OR IGNORE pins SET conversation = $id || ':' || person(conversation) WHERE phone_of(conversation) = 1;
                DELETE FROM pins WHERE phone_of(conversation) = 1;
                UPDATE contacts SET phone = $id WHERE phone = 1 AND NOT EXISTS (SELECT 1 FROM contacts WHERE phone = $id);
                DELETE FROM contacts WHERE phone = 1;
                UPDATE groups SET phone = $id WHERE phone = 1;
                DELETE FROM meta WHERE key IN ('imported:1', 'contacts:1', 'region:1');
                DELETE FROM phones WHERE id = 1;
                """, ("$id", phone));
            SetMeta("first", phone.ToString(CultureInfo.InvariantCulture));
            transaction.Commit();
            _first = phone;
        }
    }

    /// <summary>The number a phone has now, as the first one can have been taken over by another.</summary>
    public int Resolve(int phone) => phone == FirstPhone ? _first : phone;

    /// <summary>Keeps the phone's messages. What was waiting to be sent must not go out if the phone is used again later.</summary>
    public void StopUsingPhone(int id)
    {
        Execute("UPDATE phones SET in_use = 0 WHERE id = $id", ("$id", id));
        Execute("UPDATE messages SET status = 4 WHERE status = 1 AND phone_of(conversation) = $id", ("$id", id));
    }

    /// <summary>
    /// Deletes a phone and everything that came from it. Its connection must have ended first.
    /// Its number is never used again, so something old can never lead to another phone.
    /// </summary>
    public void RemovePhone(int id)
    {
        lock (_lock)
        {
            using (var transaction = _db.BeginTransaction())
            {
                SetMeta("nextphone", Convert.ToString(Scalar("SELECT MAX((SELECT MAX(id) + 1 FROM phones), COALESCE((SELECT CAST(value AS INTEGER) FROM meta WHERE key = 'nextphone'), 1))"), CultureInfo.InvariantCulture)!);
                Execute("""
                    DELETE FROM messages WHERE phone_of(conversation) = $id;
                    DELETE FROM aliases WHERE phone_of(dedupe) = $id;
                    DELETE FROM deleted WHERE phone_of(conversation) = $id;
                    DELETE FROM drafts WHERE phone_of(conversation) = $id;
                    DELETE FROM pins WHERE phone_of(conversation) = $id;
                    DELETE FROM contacts WHERE phone = $id;
                    DELETE FROM groups WHERE phone = $id;
                    DELETE FROM meta WHERE key LIKE '%:' || $id;
                    DELETE FROM phones WHERE id = $id;
                    """, ("$id", id));
                transaction.Commit();
            }
            _regions.TryRemove(id, out _);
            // Otherwise the deleted text stays in the files until something else is written there.
            try
            {
                Execute("VACUUM");
                Execute("PRAGMA wal_checkpoint(TRUNCATE)");
            }
            catch (SqliteException) { } // needs free space on the disk; everything is deleted from the tables anyway
            if (id != _first) return;
            // The copy from before the app could use several phones only has messages from this one.
            try { File.Delete(Path.Combine(Path.GetDirectoryName(_db.DataSource)!, "messages-backup.db")); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>True if the user has removed a phone, so the app must not choose one by itself.</summary>
    public bool HasRemovedPhone => GetMeta("nextphone") is not null;

    public void RenamePhone(int id, string name) => Execute("UPDATE phones SET name = $name WHERE id = $id", ("$name", name), ("$id", id));

    private void SetRegion(int phone, string region)
    {
        _regions[phone] = region;
        SetMeta($"region:{phone}", region);
    }

    public static int PhoneOf(string conversation) => int.TryParse(conversation.AsSpan(0, Math.Max(0, conversation.IndexOf(':'))), out var id) ? id : 0;

    /// <summary>The person or group, spelled the same way no matter how the address was written.</summary>
    internal string PersonFor(int phone, string address) => PhoneAddress.Normalize(address, _regions.GetValueOrDefault(phone));

    /// <summary>The conversation with an address on a phone.</summary>
    public string KeyFor(int phone, string address)
    {
        phone = Resolve(phone);
        return $"{phone}:{PersonFor(phone, address)}";
    }

    // ---- Messages ----

    /// <summary>Returns the stored message, or null if it is already known.</summary>
    public StoredMessage? AddIncoming(int phone, string address, string? name, string text, DateTimeOffset time, bool isRead, string dedupe, string? sender = null)
    {
        lock (_lock)
        {
            if (IsKnown(dedupe)) return null;
            if (FindTwin(phone, sender ?? address, text, time) is { } twin)
            {
                Execute("INSERT INTO aliases VALUES($dedupe, $id) ON CONFLICT(dedupe) DO NOTHING", ("$dedupe", dedupe), ("$id", twin.Id));
                if (isRead) Execute("UPDATE messages SET unread = 0 WHERE id = $id", ("$id", twin.Id));
                return null;
            }
            var key = KeyFor(phone, address);
            using var c = Command("""
                INSERT INTO messages(conversation, address, name, text, time, status, unread, dedupe, sender)
                VALUES($key, $address, $name, $text, $time, 0, $unread, $dedupe, $sender) ON CONFLICT(dedupe) DO NOTHING RETURNING id
                """, ("$key", key), ("$address", address), ("$name", name), ("$text", text),
                ("$time", time.ToUnixTimeMilliseconds()), ("$unread", isRead ? 0 : 1), ("$dedupe", dedupe), ("$sender", sender));
            return c.ExecuteScalar() is long id ? new(id, key, address, name, text, time, MessageStatus.Received, sender) : null;
        }
    }

    /// <summary>
    /// An iPhone can list a received message twice, a few seconds apart and with the number instead of the name, so its key differs.
    /// The same text from the same person this close in time is taken to be the same message.
    /// </summary>
    private StoredMessage? FindTwin(int phone, string from, string text, DateTimeOffset time)
    {
        phone = Resolve(phone);
        return ReadMessages("WHERE status = 0 AND phone_of(conversation) = $phone AND time BETWEEN $from AND $to ORDER BY id",
                ("$phone", phone), ("$from", (time - TwinWithin).ToUnixTimeMilliseconds()), ("$to", (time + TwinWithin).ToUnixTimeMilliseconds()))
            .FirstOrDefault(m => Plain(m.Text) == Plain(text) && IsTwin(phone, m, from, time));
    }

    private static readonly TimeSpan TwinWithin = TimeSpan.FromMinutes(1);

    private bool IsTwin(int phone, StoredMessage message, string from, DateTimeOffset time) =>
        PhoneOf(message.Conversation) == phone && (message.Time - time).Duration() <= TwinWithin && KeyFor(phone, message.Sender ?? message.Address) == KeyFor(phone, from);

    private static string Plain(string text) => text.ReplaceLineEndings("\n").Trim();

    /// <summary>
    /// Adds a message from the phone's list of sent messages. A message sent from the PC is also in that list,
    /// so it is recognised by its text and time, which also settles whether an uncertain one went out.
    /// </summary>
    public void AddSent(int phone, string address, string? name, string text, DateTimeOffset time, string dedupe)
    {
        lock (_lock)
        {
            if (IsKnown(dedupe)) return; // also one the user has deleted
            var key = KeyFor(phone, address);
            // It can have waited in the queue for up to an hour, and the clocks may differ a little.
            var (from, to) = (time - SentWithin, time.AddMinutes(2));
            var own = ReadMessages("WHERE conversation = $key AND dedupe IS NULL AND status IN (3, 5) AND time BETWEEN $from AND $to ORDER BY time, id",
                ("$key", key), ("$from", from.ToUnixTimeMilliseconds()), ("$to", to.ToUnixTimeMilliseconds()))
                .FirstOrDefault(m => Plain(m.Text) == Plain(text));
            if (own is not null) Execute("UPDATE messages SET dedupe = $dedupe, status = 3 WHERE id = $id", ("$dedupe", dedupe), ("$id", own.Id));
            // Sent from the PC and deleted there before the phone listed it.
            else if (Scalar("""
                DELETE FROM deleted WHERE rowid = (SELECT rowid FROM deleted WHERE conversation = $key AND hash = $hash AND time BETWEEN $from AND $to LIMIT 1) RETURNING 1
                """, ("$key", key), ("$hash", HashOf(text)), ("$from", from.ToUnixTimeMilliseconds()), ("$to", to.ToUnixTimeMilliseconds())) is not null)
                Execute("INSERT INTO aliases VALUES($dedupe, 0) ON CONFLICT(dedupe) DO NOTHING", ("$dedupe", dedupe));
            else Execute("""
                INSERT INTO messages(conversation, address, name, text, time, status, unread, dedupe)
                VALUES($key, $address, $name, $text, $time, 6, 0, $dedupe) ON CONFLICT(dedupe) DO NOTHING
                """, ("$key", key), ("$address", address), ("$name", name), ("$text", text), ("$time", time.ToUnixTimeMilliseconds()), ("$dedupe", dedupe));
        }
    }

    private static readonly TimeSpan SentWithin = TimeSpan.FromMinutes(65);

    /// <summary>Enough to recognise a deleted message without keeping its text.</summary>
    private static string HashOf(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Plain(text))));

    /// <summary>
    /// Deletes a message from the PC, with the reactions to it, which make no sense without it. Nothing is deleted on the phone, so what
    /// the phone calls the message is remembered, and its list does not bring it back. A message that has not been sent yet never goes out.
    /// Returns false for one that is being sent right now.
    /// </summary>
    public bool DeleteMessage(long id)
    {
        lock (_lock)
        {
            if (ReadMessages("WHERE id = $id", ("$id", id)).FirstOrDefault() is not { } message) return true;
            if (message.Status == MessageStatus.Sending) return false;
            var reactions = Reactions.To(ReadMessages("WHERE conversation = $key ORDER BY time, id", ("$key", message.Conversation)), id);
            using var transaction = _db.BeginTransaction();
            foreach (var gone in reactions.Where(r => r.Status != MessageStatus.Sending).Prepend(message)) Forget(gone);
            transaction.Commit();
            return true;
        }
    }

    /// <summary>
    /// Deletes everything in a conversation from the PC, also its draft and pin, so it leaves the list. As with <see cref="DeleteMessage"/>,
    /// nothing is deleted on the phone, and a message that is being sent right now stays.
    /// </summary>
    public void DeleteConversation(string conversation)
    {
        lock (_lock)
        {
            using var transaction = _db.BeginTransaction();
            foreach (var gone in ReadMessages("WHERE conversation = $key AND status <> 2", ("$key", conversation))) Forget(gone);
            Execute("DELETE FROM drafts WHERE conversation = $key; DELETE FROM pins WHERE conversation = $key;", ("$key", conversation));
            transaction.Commit();
        }
    }

    private void Forget(StoredMessage message)
    {
        Execute("DELETE FROM deleted WHERE time < $old", ("$old", (DateTimeOffset.Now - SentWithin - SentWithin).ToUnixTimeMilliseconds()));
        // Number 0 is no message. A number can be used again, and the key must not lead to a new message.
        Execute("""
            INSERT INTO aliases SELECT dedupe, 0 FROM messages WHERE id = $id AND dedupe IS NOT NULL ON CONFLICT(dedupe) DO NOTHING;
            UPDATE aliases SET id = 0 WHERE id = $id;
            INSERT INTO deleted SELECT conversation, time, $hash FROM messages WHERE id = $id AND dedupe IS NULL AND status IN (3, 5);
            DELETE FROM messages WHERE id = $id;
            """, ("$id", message.Id), ("$hash", HashOf(message.Text)));
    }

    public StoredMessage? Find(string dedupe)
    {
        lock (_lock) return ReadMessages("WHERE dedupe = $d", ("$d", dedupe)).FirstOrDefault();
    }

    /// <summary>Also a second copy of a message that was left out.</summary>
    public bool IsKnown(string dedupe) => Scalar("SELECT 1 FROM messages WHERE dedupe = $d UNION ALL SELECT 1 FROM aliases WHERE dedupe = $d", ("$d", dedupe)) is not null;

    /// <summary>Queues a message and removes its draft in one transaction, so the text always exists in one of the places.</summary>
    public StoredMessage Queue(int phone, string address, string text)
    {
        lock (_lock)
        {
            var key = KeyFor(phone, address);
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

    /// <summary>Only from this phone, so a message never goes out from another number than the one it was written for.</summary>
    public StoredMessage? NextQueued(int phone)
    {
        lock (_lock) return ReadMessages("WHERE status = 1 AND phone_of(conversation) = $phone ORDER BY time, id LIMIT 1", ("$phone", phone)).FirstOrDefault();
    }

    /// <summary>Returns false if the message is no longer waiting, as the user has deleted it.</summary>
    public bool StartSending(long id) => Scalar("UPDATE messages SET status = 2 WHERE id = $id AND status = 1 RETURNING id", ("$id", id)) is not null;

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
            var names = new Dictionary<string, string>();
            for (var i = 0; i < list.Count; i++)
                if (list[i].Sender is { } sender)
                {
                    if (!names.TryGetValue(sender, out var name)) names[sender] = name = GetSenderName(list[i]);
                    list[i] = list[i] with { Name = name };
                }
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
        Scalar("UPDATE messages SET unread = 0 WHERE (dedupe = $d OR id IN (SELECT id FROM aliases WHERE dedupe = $d)) AND unread = 1 RETURNING id", ("$d", dedupe)) is not null;

    public int CountUnread() => Convert.ToInt32(Scalar("SELECT COUNT(*) FROM messages WHERE unread = 1"));

    public IReadOnlyDictionary<int, int> CountUnreadByPhone()
    {
        lock (_lock)
        {
            using var c = Command("SELECT phone_of(conversation), COUNT(*) FROM messages WHERE unread = 1 GROUP BY 1");
            using var r = c.ExecuteReader();
            var counts = new Dictionary<int, int>();
            while (r.Read()) counts[r.GetInt32(0)] = r.GetInt32(1);
            return counts;
        }
    }

    /// <summary>Something new enough that the user is likely to read it on the phone soon.</summary>
    public bool HasRecentUnread(int phone) =>
        Scalar("SELECT 1 FROM messages WHERE unread = 1 AND time > $since AND phone_of(conversation) = $phone LIMIT 1",
            ("$phone", phone), ("$since", DateTimeOffset.Now.AddDays(-1).ToUnixTimeMilliseconds())) is not null;

    /// <summary>The time of the oldest message that can still be read on the phone, or that the phone must be told is read here.</summary>
    public DateTimeOffset? OldestToSettle(int phone) =>
        Scalar("SELECT MIN(time) FROM messages WHERE (unread = 1 OR tell_phone = 1) AND phone_of(conversation) = $phone", ("$phone", phone)) is long time ? ToTime(time) : null;

    public void SaveDraft(int phone, string address, string text)
    {
        var key = KeyFor(phone, address);
        if (text.Length == 0) Execute("DELETE FROM drafts WHERE conversation = $key", ("$key", key));
        else Execute("INSERT INTO drafts SELECT $key, $address, $text WHERE EXISTS (SELECT 1 FROM phones WHERE id = phone_of($key)) ON CONFLICT(conversation) DO UPDATE SET text = $text",
            ("$key", key), ("$address", address), ("$text", text));
    }

    public string GetDraft(string conversation) =>
        Scalar("SELECT text FROM drafts WHERE conversation = $key", ("$key", conversation)) as string ?? "";

    /// <summary>Pinned conversations stay at the top, sorted by name.</summary>
    public void SetPinned(int phone, string address, bool pinned)
    {
        var key = KeyFor(phone, address);
        if (pinned) Execute("INSERT INTO pins(conversation, address) VALUES($key, $address) ON CONFLICT(conversation) DO NOTHING",
            ("$key", key), ("$address", address));
        else Execute("DELETE FROM pins WHERE conversation = $key", ("$key", key));
    }

    public bool IsPinned(string conversation) => Scalar("SELECT 1 FROM pins WHERE conversation = $key", ("$key", conversation)) is not null;

    /// <summary>Pinned conversations first by name, then the others newest first, including those that only have a draft or a pin. Phone 0 means all phones.</summary>
    public IReadOnlyList<Conversation> GetConversations(string search = "", int phone = 0)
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
                    SELECT conversation AS key, address, any_name, text, time, unread_count, sender, name FROM latest WHERE n = 1
                    UNION ALL
                    SELECT conversation, address, NULL, '', NULL, 0, NULL, NULL FROM drafts
                    WHERE conversation NOT IN (SELECT conversation FROM messages)
                    UNION ALL
                    SELECT conversation, address, NULL, '', NULL, 0, NULL, NULL FROM pins
                    WHERE conversation NOT IN (SELECT conversation FROM messages UNION SELECT conversation FROM drafts)),
                titled AS (
                    SELECT r.*, COALESCE(group_title(r.key, r.address), (SELECT name FROM contacts WHERE key = person(r.key) AND name <> '' ORDER BY phone = phone_of(r.key) DESC LIMIT 1),
                                         NULLIF(r.any_name, ''), r.address) AS title,
                           COALESCE((SELECT text FROM drafts WHERE conversation = r.key), '') AS draft,
                           (SELECT photo FROM contacts WHERE key = person(r.key) AND photo IS NOT NULL ORDER BY phone = phone_of(r.key) DESC LIMIT 1) AS photo,
                           EXISTS (SELECT 1 FROM pins WHERE conversation = r.key) AS pinned
                    FROM rows r)
                SELECT key, address, title, text, time, unread_count, draft, photo, pinned, sender, name FROM titled
                WHERE ($phone = 0 OR phone_of(key) = $phone)
                  AND ($search = '' OR contains_ci(title, $search) OR contains_ci(address, $search)
                       OR EXISTS (SELECT 1 FROM messages m WHERE m.conversation = titled.key AND contains_ci(m.text, $search)))
                ORDER BY time IS NULL DESC, time DESC
                """, ("$search", search.Trim()), ("$phone", phone));
            using var r = c.ExecuteReader();
            var list = new List<Conversation>();
            while (r.Read())
                list.Add(new(r.GetString(0), PhoneOf(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetString(3),
                    r.IsDBNull(4) ? null : ToTime(r.GetInt64(4)), r.GetInt32(5), r.GetString(6),
                    r.IsDBNull(7) ? null : r.GetFieldValue<byte[]>(7), r.GetBoolean(8),
                    r.IsDBNull(9) ? "" : GetSenderName(PhoneOf(r.GetString(0)), r.GetString(9), r.IsDBNull(10) ? null : r.GetString(10))));
            // Sorted here because SQLite does not know the order of Danish letters.
            return [.. list.Where(x => x.Pinned).OrderBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase), .. list.Where(x => !x.Pinned)];
        }
    }

    // ---- Groups ----

    private string? GetGroupTitle(int phone, string address)
    {
        if (!GroupAddress.IsGroup(address)) return null;
        if (GroupAddress.IsUnknown(address)) return GroupAddress.TitleOf(address);
        lock (_lock)
            return GetGroups(phone, address).Select(g => GroupAddress.NameOf(g.Label)).FirstOrDefault(n => n is not null)
                ?? string.Join(", ", GroupAddress.MembersOf(address).DistinctBy(m => KeyFor(phone, m)).Select(m => GetTitle(phone, m)).Order(StringComparer.CurrentCultureIgnoreCase));
    }

    /// <summary>The name of the person who wrote a message in a group.</summary>
    public string GetSenderName(StoredMessage message) => GetSenderName(PhoneOf(message.Conversation), message.Sender ?? message.Address, message.Name);

    private string GetSenderName(int phone, string sender, string? given) =>
        GetTitle(phone, sender) is var title && title != sender ? title : given is { Length: > 0 } ? given : sender;

    /// <summary>What the phone has written about a group, and the members it turned out to have.</summary>
    private List<(string Label, string Address)> GetGroups(int phone, string? address = null, string? label = null)
    {
        using var c = Command("SELECT label, address FROM groups WHERE phone = $phone AND ($label IS NULL OR label = $label)", ("$phone", phone), ("$label", label));
        using var r = c.ExecuteReader();
        var list = new List<(string, string)>();
        while (r.Read()) list.Add((r.GetString(0), r.GetString(1)));
        return address is null ? list : [.. list.Where(g => KeyFor(phone, g.Item2) == KeyFor(phone, address))];
    }

    /// <summary>
    /// The group an iPhone means. Its notifications give names instead of numbers, so the group gets an address without members
    /// unless each name has exactly one number, or the user has chosen the members before.
    /// </summary>
    public string FindGroup(int phone, string sender, string senderName, string hintText)
    {
        lock (_lock)
        {
            var hint = GroupHint.Parse(hintText, name => GetNumbers(phone, name).Count > 0);
            var label = GroupAddress.UnknownOf(hint, GroupHint.Clean(senderName));
            if (sender.Contains('@') && GetTitle(phone, sender) is var name && GetNumbers(phone, name) is [var number]) sender = number; // the others are found by number
            var people = hint.People.Select(p => PhoneAddress.CanReply(p) ? p : GetNumbers(phone, p) is [var only] ? only : null).ToList();

            var certain = people.OfType<string>().Append(sender).Select(p => KeyFor(phone, p)).ToHashSet();
            var chosen = GetGroups(phone, label: label).Select(g => g.Address)
                .Where(a => certain.IsSubsetOf(GroupAddress.MembersOf(a).Select(m => KeyFor(phone, m)))).DistinctBy(a => KeyFor(phone, a)).ToList();
            if (chosen.Count == 1) return chosen[0];
            if (hint.Name is not null || hint.Others > 0 || people.Contains(null) || certain.Count != people.Count + 1 || people.Count == 0) return label;
            var address = GroupAddress.Of(people.OfType<string>().Append(sender));
            using var transaction = _db.BeginTransaction();
            RememberGroup(phone, label, address);
            transaction.Commit();
            return address;
        }
    }

    /// <summary>The numbers of a contact, or the mail addresses if there are none.</summary>
    private List<string> GetNumbers(int phone, string name)
    {
        using var c = Command("SELECT DISTINCT key, number, name FROM contacts WHERE phone = $phone AND name <> ''", ("$phone", phone));
        using var r = c.ExecuteReader();
        var (wanted, found) = (Words(name), new Dictionary<string, string>());
        while (r.Read())
            if (Words(r.GetString(2)) == wanted) found.TryAdd(r.GetString(0), r.GetString(0).StartsWith('+') ? r.GetString(0) : r.GetString(1));
        var numbers = found.Values.Where(n => !n.Contains('@')).ToList();
        return numbers.Count > 0 ? numbers : [.. found.Values];
    }

    /// <summary>First and last name can come in either order.</summary>
    private static string Words(string name) => string.Join(' ', name.ToLowerInvariant().Split([' ', ',', ';', '\u00A0'], StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));

    /// <summary>The contacts can arrive later than the messages, or be corrected on the phone.</summary>
    private void ResolveGroups(int phone)
    {
        lock (_lock)
        {
            var labels = ReadMessages("WHERE address LIKE '?%' AND phone_of(conversation) = $phone", ("$phone", phone)).Select(m => m.Address).Distinct();
            foreach (var label in labels.Where(l => GroupAddress.NamesOf(l).Count > 0).ToList())
            {
                var senders = GetSenders(KeyFor(phone, label));
                // Someone with several numbers is known by the one used for writing in the group.
                var members = GroupAddress.NamesOf(label).Select(n => FindNumber(phone, n) ?? senders.FirstOrDefault(s => Words(GetTitle(phone, s)) == Words(n)))
                    .OfType<string>().DistinctBy(m => KeyFor(phone, m)).ToList();
                if (members.Count != GroupAddress.SizeOf(label) || members.Count < 2) continue;
                using var transaction = _db.BeginTransaction();
                RememberGroup(phone, label, GroupAddress.Of(members));
                transaction.Commit();
            }
        }
    }

    /// <summary>Earlier messages that belong to the group move to it.</summary>
    private void RememberGroup(int phone, string label, string address)
    {
        // Several groups can have the same name or size, but not the same members.
        if (GroupAddress.NamesOf(label).Count > 0) Execute("DELETE FROM groups WHERE phone = $phone AND label = $label", ("$phone", phone), ("$label", label));
        else if (GetGroups(phone, address, label).Count > 0) return;
        Execute("INSERT INTO groups VALUES($phone, $label, $address)", ("$phone", phone), ("$label", label), ("$address", address));
        var members = GroupAddress.MembersOf(address).Select(m => KeyFor(phone, m)).ToHashSet();
        MoveConversation(phone, label, address, m => m.Sender is null || members.Contains(KeyFor(phone, m.Sender)));
    }

    private void MoveConversation(int phone, string from, string to, Func<StoredMessage, bool> belongs)
    {
        var (old, key) = (KeyFor(phone, from), KeyFor(phone, to));
        if (old == key) return;
        foreach (var message in ReadMessages("WHERE conversation = $old", ("$old", old)).Where(belongs))
            Execute("UPDATE messages SET conversation = $key, address = $to WHERE id = $id", ("$key", key), ("$to", to), ("$id", message.Id));
        if (Scalar("SELECT 1 FROM messages WHERE conversation = $old", ("$old", old)) is not null) return;
        Execute("""
            INSERT INTO drafts SELECT $key, $to, text FROM drafts WHERE conversation = $old
                ON CONFLICT(conversation) DO UPDATE SET text = text || char(10) || excluded.text;
            DELETE FROM drafts WHERE conversation = $old;
            UPDATE OR IGNORE pins SET conversation = $key, address = $to WHERE conversation = $old;
            DELETE FROM pins WHERE conversation = $old;
            """, ("$key", key), ("$to", to), ("$old", old));
    }

    /// <summary>The user has chosen who is in a group, or corrected it. Returns its new address.</summary>
    public string SetMembers(int phone, string address, IEnumerable<string> members)
    {
        lock (_lock)
        {
            var chosen = GroupAddress.Of(members);
            using var transaction = _db.BeginTransaction();
            if (GroupAddress.IsUnknown(address)) RememberGroup(phone, address, chosen);
            else
            {
                foreach (var (label, old) in GetGroups(phone, address))
                    Execute("UPDATE groups SET address = $new WHERE phone = $phone AND label = $label AND address = $old",
                        ("$new", chosen), ("$phone", phone), ("$label", label), ("$old", old));
                MoveConversation(phone, address, chosen, _ => true);
            }
            transaction.Commit();
            return chosen;
        }
    }

    /// <summary>True if the members come from the user or the names in a notification, so they can be corrected.</summary>
    public bool CanSetMembers(int phone, string address)
    {
        lock (_lock) return GroupAddress.IsUnknown(address) || (GroupAddress.IsGroup(address) && GetGroups(phone, address).Count > 0);
    }

    /// <summary>Those who have written in a group, which is a good start when the user chooses its members.</summary>
    public IReadOnlyList<string> GetSenders(string conversation)
    {
        lock (_lock)
            return [.. ReadMessages("WHERE conversation = $key AND sender IS NOT NULL ORDER BY time", ("$key", conversation)).Select(m => m.Sender!).DistinctBy(s => KeyFor(PhoneOf(conversation), s))];
    }

    /// <summary>The only number of a contact, or null.</summary>
    public string? FindNumber(int phone, string name)
    {
        lock (_lock) return PhoneAddress.CanReply(name) ? name : GetNumbers(phone, name) is [var only] ? only : null;
    }

    /// <summary>A group changes address when its members become known.</summary>
    public string CurrentAddress(int phone, string address)
    {
        lock (_lock)
            return GroupAddress.IsUnknown(address) && Scalar("SELECT 1 FROM messages WHERE conversation = $key", ("$key", KeyFor(phone, address))) is null
                && GetGroups(phone, label: address) is { Count: > 0 } known ? known[^1].Address : address;
    }

    /// <summary>Moves a message that was taken for a private one. The sender is null for a message the user has written.</summary>
    public void MoveToGroup(StoredMessage message, string address, string? sender) =>
        Execute("UPDATE messages SET conversation = $key, address = $address, sender = $sender WHERE id = $id",
            ("$key", KeyFor(PhoneOf(message.Conversation), address)), ("$address", address), ("$sender", sender), ("$id", message.Id));

    /// <summary>The phone's own numbers, spelled as in the keys, or null if they have not been looked up yet.</summary>
    public IReadOnlyList<string>? GetOwnNumbers(int phone) => GetMeta($"numbers:{phone}")?.Split(';', StringSplitOptions.RemoveEmptyEntries);

    public void SetOwnNumbers(int phone, IEnumerable<string> numbers) =>
        SetMeta($"numbers:{phone}", GroupAddress.Of(numbers.Select(n => PersonFor(phone, n)).Distinct()));

    /// <summary>
    /// An iPhone does not share what is written on it. But if another phone in the app is in the same group, it receives the message
    /// from the iPhone's number, so it can also be shown in the iPhone's own conversation. Returns true if something was added.
    /// </summary>
    public bool AddSentFromOtherPhones()
    {
        lock (_lock)
        {
            var added = false;
            foreach (var iPhone in GetPhones().Where(p => p.IsIPhone && p.InUse))
            {
                if (GetOwnNumbers(iPhone.Id) is not { Count: > 0 } own) continue;
                using var transaction = _db.BeginTransaction();
                foreach (var message in ReadMessages("""
                    WHERE status = 0 AND sender IS NOT NULL AND phone_of(conversation) <> $phone
                      AND NOT EXISTS (SELECT 1 FROM messages copy WHERE copy.dedupe = $phone || ':via' || char(10) || messages.dedupe)
                      AND NOT EXISTS (SELECT 1 FROM aliases WHERE aliases.dedupe = $phone || ':via' || char(10) || messages.dedupe) ORDER BY time, id
                    """, ("$phone", iPhone.Id)))
                {
                    var receiver = PhoneOf(message.Conversation);
                    if (!own.Contains(PersonFor(receiver, message.Sender!))) continue;
                    // Seen from the iPhone, the other phone is a member, and the iPhone itself is not.
                    var others = GroupAddress.MembersOf(message.Address).Select(m => PersonFor(receiver, m)).Where(m => !own.Contains(m)).ToList();
                    var groups = (GetOwnNumbers(receiver) ?? []).Select(n => GroupAddress.Of(others.Append(n))).ToList();
                    // With two SIM cards, only a group that is known already tells which number is the member.
                    var group = groups.Count == 1 ? groups[0] : groups.FirstOrDefault(g => Scalar("SELECT 1 FROM messages WHERE conversation = $key", ("$key", KeyFor(iPhone.Id, g))) is not null);
                    if (group is null || others.Count == 0) continue;
                    var dedupe = (string)Scalar("SELECT dedupe FROM messages WHERE id = $id", ("$id", message.Id))!;
                    AddSent(iPhone.Id, group, null, message.Text, message.Time, $"{iPhone.Id}:via\n{dedupe}");
                    added = true;
                }
                transaction.Commit();
            }
            return added;
        }
    }

    /// <summary>Received messages from a short time span that are not known to belong to a group.</summary>
    public IReadOnlyList<StoredMessage> GetPrivate(int phone, DateTimeOffset from, DateTimeOffset to)
    {
        lock (_lock)
            return ReadMessages("WHERE status = 0 AND sender IS NULL AND time BETWEEN $from AND $to AND phone_of(conversation) = $phone",
                ("$from", from.ToUnixTimeMilliseconds()), ("$to", to.ToUnixTimeMilliseconds()), ("$phone", phone));
    }

    // ---- Contacts. Each phone has its own, but names are also looked up in those of the other phones. ----

    public void ReplaceContacts(int phone, IEnumerable<Contact> contacts)
    {
        // Normalising hundreds of numbers is slow, so it happens outside the lock.
        var all = contacts.ToList();
        if (PhoneAddress.GuessRegion(all.SelectMany(c => c.PhoneNumbers)) is { } region && region != _regions.GetValueOrDefault(phone)) ChangeRegion(phone, region);
        var rows = all.SelectMany(c => c.PhoneNumbers.Concat(c.Emails)
            .Select(a => (Key: PersonFor(phone, a), Address: a, c.Name, c.Photo))).ToList();
        lock (_lock)
        {
            using var transaction = _db.BeginTransaction();
            Execute("DELETE FROM contacts WHERE phone = $phone", ("$phone", phone));
            foreach (var row in rows)
                Execute("INSERT INTO contacts(phone, key, number, name, photo) VALUES($phone, $key, $number, $name, $photo)",
                    ("$phone", phone), ("$key", row.Key), ("$number", row.Address), ("$name", row.Name), ("$photo", row.Photo));
            transaction.Commit();
        }
        ResolveGroups(phone);
    }

    /// <summary>Moves existing messages, drafts and pins to the keys they get with the right country.</summary>
    private void ChangeRegion(int phone, string region)
    {
        lock (_lock)
        {
            using var transaction = _db.BeginTransaction();
            SetRegion(phone, region);
            var own = ("$phone", (object?)phone);
            foreach (var table in new[] { "messages", "drafts", "pins" })
            {
                var addresses = new List<string>();
                using (var c = Command($"SELECT DISTINCT address FROM {table} WHERE phone_of(conversation) = $phone", own))
                using (var r = c.ExecuteReader())
                    while (r.Read()) addresses.Add(r.GetString(0));
                // OR IGNORE: if both spellings have a draft, neither is overwritten.
                foreach (var address in addresses)
                    Execute($"UPDATE OR IGNORE {table} SET conversation = $key WHERE address = $address AND phone_of(conversation) = $phone",
                        ("$key", KeyFor(phone, address)), ("$address", address), own);
                // Two spellings of one person were both pinned: keep one.
                if (table == "pins")
                    foreach (var address in addresses)
                        Execute("DELETE FROM pins WHERE address = $address AND phone_of(conversation) = $phone AND conversation <> $key",
                            ("$key", KeyFor(phone, address)), ("$address", address), own);
            }
            transaction.Commit();
        }
    }

    /// <summary>
    /// From all phones, as a person can be written to from another phone than the one that knows the name.
    /// Those numbers are given with their country, as the phones can be from different ones.
    /// </summary>
    public IReadOnlyList<ContactEntry> FindContacts(string search, int phone, int max = 8)
    {
        lock (_lock)
        {
            using var c = Command("""
                SELECT key, CASE WHEN phone = $phone OR key NOT LIKE '+%' THEN number ELSE key END, name FROM contacts
                WHERE (contains_ci(name, $s) OR contains_ci(REPLACE(number, ' ', ''), REPLACE($s, ' ', '')) OR contains_ci(key, REPLACE($s, ' ', '')))
                  AND (phone = $phone OR NOT EXISTS (SELECT 1 FROM contacts own WHERE own.key = contacts.key AND own.phone = $phone))
                GROUP BY key, name ORDER BY name COLLATE NOCASE LIMIT $max
                """, ("$s", search.Trim()), ("$phone", phone), ("$max", max));
            using var r = c.ExecuteReader();
            var list = new List<ContactEntry>();
            while (r.Read()) list.Add(new(r.GetString(0), r.GetString(1), r.GetString(2)));
            return list;
        }
    }

    public string GetTitle(int phone, string address)
    {
        if (GetGroupTitle(phone, address) is { } title) return title;
        var key = KeyFor(phone, address);
        return Scalar("SELECT name FROM contacts WHERE key = person($key) AND name <> '' ORDER BY phone = $phone DESC LIMIT 1", ("$key", key), ("$phone", phone)) as string
            ?? Scalar("SELECT name FROM messages WHERE conversation = $key AND name <> '' LIMIT 1", ("$key", key)) as string
            ?? address;
    }

    public byte[]? GetPhoto(string conversation) =>
        Scalar("SELECT photo FROM contacts WHERE key = person($key) AND photo IS NOT NULL ORDER BY phone = phone_of($key) DESC LIMIT 1", ("$key", conversation)) as byte[];

    public string? GetMeta(string key) => Scalar("SELECT value FROM meta WHERE key = $key", ("$key", key)) as string;

    public void SetMeta(string key, string value) =>
        Execute("INSERT INTO meta VALUES($key, $value) ON CONFLICT(key) DO UPDATE SET value = $value", ("$key", key), ("$value", value));

    private List<StoredMessage> ReadMessages(string where, params (string, object?)[] parameters)
    {
        using var c = Command("SELECT id, conversation, address, name, text, time, status, sender FROM messages " + where, parameters);
        using var r = c.ExecuteReader();
        var list = new List<StoredMessage>();
        while (r.Read())
            list.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                r.GetString(4), ToTime(r.GetInt64(5)), (MessageStatus)r.GetInt32(6), r.IsDBNull(7) ? null : r.GetString(7)));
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
