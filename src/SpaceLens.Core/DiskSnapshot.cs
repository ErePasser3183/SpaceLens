using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace SpaceLens.Core;

// Entries keep one path component and a parent index. Lookup by (parent, name) is exact
// even if two names hash to the same bucket. No full per-file paths are materialized.
public sealed partial class DiskSnapshot
{
    private const int Magic = 0x31444C53; // SLD1
    private const long Unknown = -1;
    private const int Missing = -1, Excluded = -2;
    private readonly record struct Entry(string Name, long Bytes, int ParentAndKind, int Next)
    {
        public int Parent => ParentAndKind >> 1;
        public bool Directory => (ParentAndKind & 1) != 0;
    }
    private readonly Entry[] entries;
    private readonly int[] heads;
    private readonly ConditionalWeakTable<NodeStore, Comparison> comparisons = new();
    public string Root => entries[0].Name;
    public DateTime CreatedUtc { get; }
    public int Count => entries.Length;

    private DiskSnapshot(int count, DateTime created)
    {
        entries = new Entry[count];
        heads = new int[count];
        CreatedUtc = created;
    }

    private int Bucket(int parent, string name) =>
        (int)((uint)HashCode.Combine(parent, StringComparer.OrdinalIgnoreCase.GetHashCode(name)) % (uint)heads.Length);

    private void Insert(int index, string name, long bytes, int parentAndKind)
    {
        int bucket = Bucket(parentAndKind >> 1, name);
        entries[index] = new Entry(name, bytes, parentAndKind, heads[bucket]);
        heads[bucket] = index;
    }

    private int FindEntry(int parent, string name)
    {
        if (parent < 0) return parent;
        for (int i = heads[Bucket(parent, name)]; i != 0; i = entries[i].Next)
        {
            ref readonly var entry = ref entries[i];
            if (entry.Parent == parent && string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return Missing;
    }

    private int Find(int parent, DiskNode node)
    {
        int id = FindEntry(parent, node.Name);
        if (id < 0) return id;
        if (entries[id].Bytes == Unknown) return Excluded;
        return entries[id].Directory == node.IsDirectory ? id : Missing;
    }

    public bool MatchesRoot(string path) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)),
        Path.TrimEndingDirectorySeparator(Root), StringComparison.OrdinalIgnoreCase);

    public static DiskSnapshot Capture(ScanResult result, CancellationToken token = default)
    {
        var store = result.Store;
        lock (store.SyncRoot)
        {
            token.ThrowIfCancellationRequested();
            if (result.Cancelled || !store.Complete || store.Count == 0 || (store[0].Flags & (NodeFlags.Link | NodeFlags.Unreadable)) != 0)
                throw new InvalidOperationException("请先完成一次可读取的扫描，再保存快照。");

            var snapshot = new DiskSnapshot(store.Count - store.RemovedCount, DateTime.UtcNow);
            int[]? ids = store.RemovedCount == 0 ? null : new int[store.Count];
            int index = 0;
            for (int i = 0; i < store.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var node = store[i];
                if ((node.Flags & NodeFlags.Removed) != 0) continue;
                if (ids is not null) ids[i] = index;
                int parent = i == 0 ? 0 : ids?[node.Parent] ?? node.Parent;
                long bytes = (node.Flags & (NodeFlags.Link | NodeFlags.Unreadable)) != 0 ? Unknown : node.Bytes;
                snapshot.Insert(index++, i == 0 ? Path.GetFullPath(node.Name) : node.Name, bytes,
                    (parent << 1) | (node.IsDirectory ? 1 : 0));
            }
            return snapshot;
        }
    }

    internal sealed class Comparison
    {
        internal long Revision = -1;
        internal long[] Growth = [];
        internal int[] Previous = [];
    }

    // The caller holds the store lock. Children follow their parents in every NodeStore.
    // Match in one forward pass, then sum positive file changes in a single reverse pass.
    // Keep results across depth, sorting, search and navigation changes.
    internal Comparison CompareLocked(NodeStore store, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!MatchesRoot(store[0].Name)) throw new ArgumentException("快照与当前扫描目录不一致。", nameof(store));
        var state = comparisons.GetValue(store, static _ => new Comparison());
        if (state.Revision == store.Revision) return state;
        if (state.Previous.Length < store.Count)
        {
            // Reserve a little space for live file creation so a single new node
            // doesn't reallocate both full-size arrays on every refresh.
            int capacity = store.Count + Math.Clamp(store.Count / 64, 32, 32768);
            state.Previous = new int[capacity];
            state.Growth = new long[capacity];
        }
        state.Previous[0] = store.Complete && (store[0].Flags & (NodeFlags.Link | NodeFlags.Unreadable)) == 0
            ? 0 : Excluded;
        state.Growth[0] = 0;
        for (int i = 1; i < store.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var node = store[i];
            int previous = (node.Flags & (NodeFlags.Removed | NodeFlags.Link | NodeFlags.Unreadable)) != 0
                ? Excluded : Find(state.Previous[node.Parent], node);
            state.Previous[i] = previous;
            state.Growth[i] = previous == Excluded || node.IsDirectory ? 0
                : Math.Max(0, node.Bytes - (previous == Missing ? 0 : entries[previous].Bytes));
        }
        for (int i = store.Count - 1; i > 0; i--)
        {
            token.ThrowIfCancellationRequested();
            if (state.Growth[i] > 0) state.Growth[store[i].Parent] += state.Growth[i];
        }
        state.Revision = store.Revision;
        return state;
    }

    public long Growth(NodeStore store, int id, CancellationToken token = default)
    {
        lock (store.SyncRoot)
        {
            if (!store.IsActive(id)) return 0;
            return CompareLocked(store, token).Growth[id];
        }
    }

    internal string Detail(Comparison state, int id, DiskNode node)
    {
        int previous = state.Previous[id];
        string before = previous == Missing ? "新增路径" : "上次 " + DisplayFormat.Size(entries[previous].Bytes);
        string label = node.IsDirectory ? "文件增长合计" : "增长";
        return $"{node.Name}\n{before} · 当前 {DisplayFormat.Size(node.Bytes)}\n{label} +{DisplayFormat.Size(state.Growth[id])}";
    }

    // Only store name components, byte counts and parent links. Variable-length integers
    // keep small files compact. Write alongside the destination before replacing a good baseline.
    public void Save(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536))
            {
                stream.Position = SHA256.HashSizeInBytes;
                using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
                writer.Write(Magic);
                writer.Write(CreatedUtc.Ticks);
                writer.Write(Count);
                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    writer.Write7BitEncodedInt(entry.ParentAndKind);
                    writer.Write7BitEncodedInt64(entry.Bytes);
                    writer.Write(entry.Name);
                }
                writer.Flush();
                stream.Position = SHA256.HashSizeInBytes;
                var digest = SHA256.HashData(stream);
                stream.Position = 0;
                stream.Write(digest);
                stream.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    public static DiskSnapshot Load(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        using var reader = new BinaryReader(stream);
        const string invalid = "快照不完整或格式不受支持，请重新保存。";
        try
        {
            var digest = reader.ReadBytes(SHA256.HashSizeInBytes);
            if (!digest.AsSpan().SequenceEqual(SHA256.HashData(stream))) throw new InvalidDataException(invalid);
            stream.Position = SHA256.HashSizeInBytes;
            if (reader.ReadInt32() != Magic) throw new InvalidDataException(invalid);
            var created = new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
            int count = reader.ReadInt32();
            if (count < 1 || count > (stream.Length - stream.Position) / 4) throw new InvalidDataException(invalid);
            var snapshot = new DiskSnapshot(count, created);
            var encoding = new UTF8Encoding(false, true);
            byte[] buffer = new byte[1024];
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                int packed = reader.Read7BitEncodedInt();
                long bytes = reader.Read7BitEncodedInt64();
                int length = reader.Read7BitEncodedInt();
                if (length is < 1 or > 131072 || bytes < Unknown || packed < 0 ||
                    (i == 0 ? packed != 1 || bytes == Unknown : (packed >> 1) >= i || !snapshot.entries[packed >> 1].Directory))
                    throw new InvalidDataException(invalid);
                if (length > buffer.Length) buffer = new byte[length];
                stream.ReadExactly(buffer, 0, length);
                string name = encoding.GetString(buffer, 0, length);
                if (name.Contains('\0') || (i == 0 ? !Path.IsPathFullyQualified(name)
                    : name is "." or ".." || name.AsSpan().IndexOfAny('\\', '/', ':') >= 0))
                    throw new InvalidDataException(invalid);
                snapshot.Insert(i, name, bytes, packed);
            }
            if (stream.Position != stream.Length) throw new InvalidDataException(invalid);
            return snapshot;
        }
        catch (Exception ex) when (ex is EndOfStreamException or FormatException or ArgumentException)
        {
            throw new InvalidDataException(invalid, ex);
        }
    }
}
