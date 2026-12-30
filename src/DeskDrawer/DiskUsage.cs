using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;

namespace DeskDrawer;

/// One folder of a disk-space count: what lies directly in it, and everything below.
internal sealed class UsageNode(string name, UsageNode? parent)
{
    public readonly string Name = name;
    public readonly UsageNode? Parent = parent;
    public readonly List<UsageNode> Dirs = new();   // lock it: the count adds to it while the window reads it
    public long Own, Total;
    private int _early;   // folders made before the count listed them (someone opened one first): they sit at the front of Dirs

    /// The node for a folder being listed: the one made early for it, else a new one.
    public UsageNode Take(string name)
    {
        lock (Dirs)
        {
            for (int i = 0; i < Math.Min(_early, Dirs.Count); i++) if (Dirs[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return Dirs[i];
            var n = new UsageNode(name, this); Dirs.Add(n); return n;
        }
    }
    /// The node of a folder the window is asking for, made now when the count has not got to it.
    public UsageNode Early(string name)
    {
        lock (Dirs)
        {
            var n = Dirs.Find(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (n == null) { Dirs.Insert(0, n = new UsageNode(name, this)); _early++; }
            return n;
        }
    }

    public void Add(long bytes) { for (var n = this; n != null; n = n.Parent) Interlocked.Add(ref n.Total, bytes); }
    public Dictionary<string, UsageNode> Children() { lock (Dirs) { var d = new Dictionary<string, UsageNode>(StringComparer.OrdinalIgnoreCase); foreach (var n in Dirs) d[n.Name] = n; return d; } }
}

/// Counts what every folder under one folder takes on the disk, on a few background threads. Reads only folder listings: online-only files are never
/// opened (they count as nothing), and links and junctions are not followed, so nothing is counted twice through them.
internal sealed class UsageScan
{
    private const int Workers = 4;
    public readonly string Root;
    public readonly UsageNode Tree;
    public readonly CancellationTokenSource Cts = new();
    public readonly Stopwatch Clock = Stopwatch.StartNew();
    public volatile bool Done;
    internal Action? Walked;   // the self-test changes files here, while the count still counts as running
    public volatile string Where = "";
    public long Items; public int Online, Denied;

    private readonly DateTime _started = DateTime.UtcNow.AddSeconds(-3);   // a folder changed since then may differ from what was counted (-3 s: coarse file times)
    private readonly List<(UsageNode Node, string Dir)> _later = new();
    private readonly object _rereading = new();

    public UsageScan(string root) { Root = root; Tree = new UsageNode(root, null); }
    public void Stop() => Cts.Cancel();

    public static long OnDisk(FileAttributes a, long length) => FileText.IsOnlineOnly(a) ? 0 : length;

    public void Start()
    {
        var thread = new Thread(() => { Walk(Tree, Root, Workers, Cts.Token); Walked?.Invoke(); if (!Cts.IsCancellationRequested) Finish(); }) { IsBackground = true };   // not lowered: see Walk
        thread.Start();
    }

    /// A folder shown again while the count still runs (something in it may have been deleted or renamed, after it was read): it is brought in line
    /// before the count says it is done. False = it is done already, so the caller does that itself.
    public bool Later(UsageNode node, string dir) { lock (_later) { if (Done) return false; _later.Add((node, dir)); return true; } }

    private void Finish()
    {
        while (true)
        {
            (UsageNode Node, string Dir) next;
            lock (_later) { if (_later.Count == 0) { Clock.Stop(); Done = true; return; } next = _later[^1]; _later.RemoveAt(_later.Count - 1); }
            try { Reconcile(next.Node, next.Dir, Cts.Token); }
            catch (OperationCanceledException) { return; }
            catch { }   // gone meanwhile: nothing left to bring in line
        }
    }

    /// The node of a folder inside this count. One the count has not got to yet gets its node now, so opening it never starts the count over.
    /// Null = not part of this count: somewhere else, or behind a link (links are not counted).
    public UsageNode? Find(string path)
    {
        string root = Root.TrimEnd('\\'), p = path.TrimEnd('\\');
        if (p.Equals(root, StringComparison.OrdinalIgnoreCase)) return Tree;
        if (!p.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return null;
        var node = Tree; var at = root;
        foreach (var part in p[(root.Length + 1)..].Split('\\'))
        {
            at += "\\" + part;
            if (node.Children().TryGetValue(part, out var next)) { node = next; continue; }
            if (Directory.Exists(at) && IsLink(at)) return null;
            node = node.Early(part);
        }
        return node;
    }

    /// Fills everything below start (which sits at path). The threads keep the normal priority: clearing memory runs on whichever thread asked for more, with the
    /// window waiting, and on a low-priority thread a busy PC held it up for over a second. They mostly wait for the disk anyway.
    public void Walk(UsageNode start, string path, int workers, CancellationToken ct)
    {
        using var work = new BlockingCollection<(UsageNode Node, string Path)>(new Turns(start));
        int open = 1; work.Add((start, path));
        void One()
        {
            try
            {
                foreach (var (node, dir) in work.GetConsumingEnumerable(ct))
                {
                    Read(node, dir, ct, child => { Interlocked.Increment(ref open); work.Add((child, Path.Join(dir, child.Name))); });
                    if (Interlocked.Decrement(ref open) == 0) work.CompleteAdding();
                }
            }
            catch (OperationCanceledException) { }
        }
        var threads = Enumerable.Range(1, workers - 1).Select(_ => new Thread(One) { IsBackground = true }).ToList();
        foreach (var th in threads) th.Start();
        One();
        foreach (var th in threads) th.Join();
    }

    /// The folders waiting to be listed: one pile for each folder directly inside, taken in turn, so the small rows have their final size early instead
    /// of waiting behind a big one. Each pile is last in, first out, which keeps it short.
    internal sealed class Turns(UsageNode start) : IProducerConsumerCollection<(UsageNode Node, string Path)>
    {
        private readonly Dictionary<UsageNode, Stack<(UsageNode Node, string Path)>> _piles = new();
        private readonly Queue<Stack<(UsageNode Node, string Path)>> _turn = new();
        private int _count;

        public bool TryAdd((UsageNode Node, string Path) item)
        {
            var top = item.Node;
            while (top != start && top.Parent != start) top = top.Parent!;
            lock (_turn)
            {
                if (!_piles.TryGetValue(top, out var pile)) _piles[top] = pile = new();
                if (pile.Count == 0) _turn.Enqueue(pile);
                pile.Push(item); _count++;
            }
            return true;
        }
        public bool TryTake(out (UsageNode Node, string Path) item)
        {
            lock (_turn)
            {
                if (!_turn.TryDequeue(out var pile)) { item = default; return false; }
                item = pile.Pop(); _count--;
                if (pile.Count > 0) _turn.Enqueue(pile);
                return true;
            }
        }
        public int Count { get { lock (_turn) return _count; } }
        public (UsageNode Node, string Path)[] ToArray() { lock (_turn) return _turn.SelectMany(p => p).ToArray(); }
        public void CopyTo((UsageNode Node, string Path)[] array, int index) => ToArray().CopyTo(array, index);
        void ICollection.CopyTo(Array array, int index) => ToArray().CopyTo(array, index);
        public IEnumerator<(UsageNode Node, string Path)> GetEnumerator() => ((IEnumerable<(UsageNode, string)>)ToArray()).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        bool ICollection.IsSynchronized => false;
        object ICollection.SyncRoot => _turn;
    }

    private void Read(UsageNode node, string dir, CancellationToken ct, Action<UsageNode> found)
    {
        Where = dir; long own = 0;
        try
        {
            var items = new FileSystemEnumerable<(string? Folder, long Bytes, FileAttributes Attributes)>(dir,
                (ref FileSystemEntry e) => (e.IsDirectory ? e.FileName.ToString() : null, e.IsDirectory ? 0 : e.Length, e.Attributes),
                new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false });
            foreach (var (folder, bytes, attributes) in items)
            {
                ct.ThrowIfCancellationRequested(); Interlocked.Increment(ref Items);
                if (folder == null) { if (FileText.IsOnlineOnly(attributes)) Interlocked.Increment(ref Online); own += OnDisk(attributes, bytes); continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0 && IsLink(Path.Join(dir, folder))) continue;   // OneDrive's cloud folders are not links: they are listed
                found(node.Take(folder));
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { Interlocked.Increment(ref Denied); }
        Interlocked.Add(ref node.Own, own); node.Add(own);
    }

    public static bool IsLink(string dir) { try { return new DirectoryInfo(dir).LinkTarget != null; } catch { return true; } }

    /// After a delete, an undo or a paste: brings one counted folder in line with what is on disk now, without counting the whole tree again.
    /// The folders in it that changed since the count are read again too (something may have been moved or dropped into one).
    public void Reconcile(UsageNode node, string dir, CancellationToken ct)
    {
        lock (_rereading)
        {
            Reread(node, dir, ct, 1);
            // what was just recycled went two folders down, and no date above that changes: without this a drive's total dropped by what is still on it
            if (node == Tree && Tree.Children().TryGetValue("$Recycle.Bin", out var bin))
                try { Reread(bin, Path.Join(dir, bin.Name), ct, 1); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // shortcut: only one level below is looked at, so a change deeper than that shows after F5 ("Count again")
    private void Reread(UsageNode node, string dir, CancellationToken ct, int below)
    {
        long own = 0; var here = node.Children(); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fi in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 }))
        {
            ct.ThrowIfCancellationRequested();
            if (fi is FileInfo f) { try { own += OnDisk(f.Attributes, f.Length); } catch { } continue; }
            if (((DirectoryInfo)fi).LinkTarget != null) continue;
            seen.Add(fi.Name);
            if (here.TryGetValue(fi.Name, out var old))
            {   // the date is asked of the folder itself: the one in its parent's listing can be out of date
                if (below > 0 && Directory.GetLastWriteTimeUtc(fi.FullName) >= _started)
                    try { Reread(old, fi.FullName, ct, below - 1); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                continue;
            }
            var child = node.Take(fi.Name);
            Walk(child, fi.FullName, 2, ct);
            if (ct.IsCancellationRequested) { lock (node.Dirs) node.Dirs.Remove(child); node.Add(-Interlocked.Read(ref child.Total)); }   // half counted would stay half counted
            ct.ThrowIfCancellationRequested();
        }
        foreach (var gone in here.Values.Where(n => !seen.Contains(n.Name))) { lock (node.Dirs) node.Dirs.Remove(gone); node.Add(-Interlocked.Read(ref gone.Total)); }
        long was = Interlocked.Exchange(ref node.Own, own); node.Add(own - was);
    }
}
