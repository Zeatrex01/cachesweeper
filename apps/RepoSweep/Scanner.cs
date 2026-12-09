// ============================================================================
//  RepoSweep - scanner. Reads only: nothing here deletes, moves or writes.
//  Finds project folders, reads their git state, groups copies of the same
//  project and suggests what to keep. File lists come from the disk or from
//  an Everything file list (.efu) when one is given.
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RepoSweep
{
    class Entry
    {
        public string Name;
        public bool Dir, Link;
        public long Size;
        public DateTime Mtime;
    }

    interface IFileSource
    {
        List<Entry> List(string dir);
        bool Has(string dir, string name);
    }

    class DiskSource : IFileSource
    {
        readonly List<string> _errors;
        public DiskSource(List<string> errors) { _errors = errors; }

        public List<Entry> List(string dir)
        {
            var res = new List<Entry>();
            try
            {
                foreach (var fi in new DirectoryInfo(Long(dir)).EnumerateFileSystemInfos())
                {
                    var a = fi.Attributes;
                    bool d = (a & FileAttributes.Directory) != 0;
                    // A reparse point on a folder is a link or junction: skipped. On a file it is
                    // usually a cloud placeholder (OneDrive), which is still a real file.
                    var e = new Entry { Name = fi.Name, Dir = d, Link = d && (a & FileAttributes.ReparsePoint) != 0, Mtime = fi.LastWriteTimeUtc };
                    if (!d) { var f = fi as FileInfo; if (f != null) e.Size = f.Length; }
                    res.Add(e);
                }
            }
            catch (Exception ex) { _errors.Add(dir + "  " + ex.Message); }
            return res;
        }

        public bool Has(string dir, string name)
        {
            var p = Long(Path.Combine(dir, name));
            return Directory.Exists(p) || File.Exists(p);
        }

        /// <summary>Paths past the old 260-character limit (deep worktrees, node_modules) are read
        /// through the \\?\ form. Needs the long-path switches set in Main.</summary>
        static string Long(string p)
        {
            if (p.Length < 240 || p.StartsWith(@"\\?\")) return p;
            return p.StartsWith(@"\\") ? @"\\?\UNC\" + p.Substring(2) : @"\\?\" + p;
        }
    }

    /// <summary>An Everything file list (EFU): CSV with Filename, Size, Date Modified, Date Created, Attributes.
    /// Dates are FILETIME or ISO 8601; attribute 16 is a folder, 0x400 a reparse point.</summary>
    class EfuSource : IFileSource
    {
        readonly Dictionary<string, Dictionary<string, Entry>> _dirs =
            new Dictionary<string, Dictionary<string, Entry>>(StringComparer.OrdinalIgnoreCase);
        public int Files, Rows;
        public string FileName;

        static string Key(string p) { return p.TrimEnd('\\', '/'); }

        public bool Covers(string dir) { return _dirs.ContainsKey(Key(dir)); }

        public List<Entry> List(string dir)
        {
            Dictionary<string, Entry> m;
            return _dirs.TryGetValue(Key(dir), out m) ? m.Values.ToList() : new List<Entry>();
        }

        public bool Has(string dir, string name)
        {
            Dictionary<string, Entry> m;
            return _dirs.TryGetValue(Key(dir), out m) && m.ContainsKey(name);
        }

        Dictionary<string, Entry> EnsureDir(string p)
        {
            p = Key(p);
            Dictionary<string, Entry> m;
            if (_dirs.TryGetValue(p, out m)) return m;
            m = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            _dirs[p] = m;
            int cut = p.LastIndexOfAny(new[] { '\\', '/' });
            if (cut > 0)
            {
                var parent = EnsureDir(p.Substring(0, cut));
                var name = p.Substring(cut + 1);
                if (!parent.ContainsKey(name)) parent[name] = new Entry { Name = name, Dir = true };
            }
            return m;
        }

        public static EfuSource Load(string file)
        {
            var src = new EfuSource { FileName = file };
            using (var r = new StreamReader(file, Encoding.UTF8, true, 1 << 16))
            {
                var head = ReadRow(r);
                if (head == null) return src;
                int iN = -1, iS = -1, iM = -1, iA = -1;
                for (int i = 0; i < head.Count; i++)
                {
                    var h = head[i].Trim().ToLowerInvariant();
                    if (h == "filename") iN = i; else if (h == "size") iS = i;
                    else if (h == "date modified") iM = i; else if (h == "attributes") iA = i;
                }
                if (iN < 0) return src;
                string baseDir = Path.GetDirectoryName(Path.GetFullPath(file));
                List<string> row;
                while ((row = ReadRow(r)) != null)
                {
                    if (row.Count <= iN || row[iN].Length == 0) continue;
                    try { src.AddRow(row, iN, iS, iM, iA, baseDir); }
                    catch (ArgumentException) { }          // a name Windows would not accept
                }
            }
            return src;
        }

        void AddRow(List<string> row, int iN, int iS, int iM, int iA, string baseDir)
        {
            string fn = row[iN];
            if (!Path.IsPathRooted(fn) || fn.StartsWith("\\") && !fn.StartsWith("\\\\")) fn = Path.Combine(baseDir, fn.TrimStart('\\', '/'));
            long attr = 0;
            if (iA >= 0 && iA < row.Count && row[iA].Length > 0)
            {
                var a = row[iA];
                if (a.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) long.TryParse(a.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out attr);
                else long.TryParse(a, out attr);
            }
            bool isDir = fn.EndsWith("\\") || fn.EndsWith("/") || (attr & 16) != 0;
            string clean = Key(fn);
            int cut = clean.LastIndexOfAny(new[] { '\\', '/' });
            if (cut <= 0) return;
            string name = clean.Substring(cut + 1);
            var parent = EnsureDir(clean.Substring(0, cut));
            var e = new Entry { Name = name, Dir = isDir, Link = isDir && (attr & 0x400) != 0 };
            if (iS >= 0 && iS < row.Count) long.TryParse(row[iS], out e.Size);
            if (iM >= 0 && iM < row.Count) e.Mtime = ParseDate(row[iM]);
            parent[name] = e;
            if (isDir && !e.Link) EnsureDir(clean);
            else if (!isDir) Files++;
            Rows++;
        }

        static DateTime ParseDate(string v)
        {
            if (string.IsNullOrEmpty(v)) return DateTime.MinValue;
            long ft;
            if (long.TryParse(v, out ft)) { try { return DateTime.FromFileTimeUtc(ft); } catch { return DateTime.MinValue; } }
            DateTime d;
            return DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out d) ? d : DateTime.MinValue;
        }

        /// <summary>One CSV record; quoted fields may hold commas, doubled quotes and newlines.</summary>
        static List<string> ReadRow(StreamReader r)
        {
            int c = r.Read();
            while (c == '\r' || c == '\n') c = r.Read();
            if (c < 0) return null;
            var row = new List<string>();
            var sb = new StringBuilder();
            bool q = false;
            while (c >= 0)
            {
                char ch = (char)c;
                if (q)
                {
                    if (ch == '"') { if (r.Peek() == '"') { sb.Append('"'); r.Read(); } else q = false; }
                    else sb.Append(ch);
                }
                else if (ch == '"') q = true;
                else if (ch == ',') { row.Add(sb.ToString()); sb.Clear(); }
                else if (ch == '\r' || ch == '\n') break;
                else sb.Append(ch);
                c = r.Read();
            }
            row.Add(sb.ToString());
            return row;
        }
    }

    // ------------------------------------------------------------------------
    class GitInfo
    {
        public List<string> Remotes = new List<string>(), RemoteKeys = new List<string>(), Roots = new List<string>();
        public string Branch;
        public DateTime LastCommit = DateTime.MinValue;
        public int Dirty, Stashes;
        public int Unpushed = -1;
        public bool NoCommits, Readable;
    }

    class Unit
    {
        public int Id;
        public string Path, Name, Kind;     // Kind: git | folder | loose
        public long Size, Regen, GitSize;
        public int Files;
        public DateTime Newest = DateTime.MinValue;
        public HashSet<string> Sigs = new HashSet<string>();
        public GitInfo Git;
        public int Group = -1;
        public bool Keeper;
        public int Contained = -1;           // % of this copy's files found in the group's keeper
        public string Action, Note;          // Action: keep | delete | push | archive

        public DateTime LastActivity { get { return Git != null && Git.LastCommit > Newest ? Git.LastCommit : Newest; } }
        public long Content { get { return Math.Max(0, Size - Regen - GitSize); } }
    }

    class Group
    {
        public int Id;
        public List<Unit> Units = new List<Unit>();
        public Unit Keeper;
        public HashSet<string> Reasons = new HashSet<string>();
        public long Size;
    }

    class Item { public string Path, Kind; public long Size; public DateTime Mtime; public int Unit = -1; }

    class ScanResult
    {
        public List<Unit> Units = new List<Unit>();
        public List<Group> Groups = new List<Group>();
        public List<Item> Regen = new List<Item>(), Big = new List<Item>(), Tops = new List<Item>();
        public List<string> Errors = new List<string>();
        public string Source = "disk";       // disk | everything
        public string Notice;
        public TimeSpan Took;
        public long Scanned, RegenBytes, DeleteBytes, ArchiveBytes;
        public int PushCount, FilesSeen;
    }

    // ------------------------------------------------------------------------
    class Scanner
    {
        // Folders tools can rebuild. Some only count when their parent looks like that kind of project.
        static readonly HashSet<string> RegenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "node_modules", ".godot", ".import", "build", "dist", "out", ".next", ".nuxt", ".svelte-kit", ".parcel-cache",
            ".turbo", ".cache", ".vite", ".venv", "venv", "env", "__pycache__", ".pytest_cache", ".mypy_cache", ".gradle",
            "target", "obj", "Library", "Temp", "Logs", "Intermediate", "DerivedDataCache", "Binaries", ".angular",
            "coverage", "test-results", "playwright-report", "chrome-profile", ".tox", "bower_components", ".expo",
            ".dart_tool", "Pods"
        };
        static readonly Dictionary<string, string[]> RegenNeeds = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "Library", new[] { "Assets", "ProjectSettings" } }, { "Temp", new[] { "Assets", "ProjectSettings" } },
            { "Logs", new[] { "Assets", "ProjectSettings" } }, { "obj", new[] { "*.csproj", "*.sln" } },
            { "Binaries", new[] { "*.uproject" } }, { "Intermediate", new[] { "*.uproject" } },
            { "DerivedDataCache", new[] { "*.uproject" } }, { "target", new[] { "Cargo.toml", "pom.xml" } },
            { "out", new[] { "package.json", "tsconfig.json" } }, { "env", new[] { "requirements.txt", "pyproject.toml" } },
            { "build", new[] { "package.json", "CMakeLists.txt", "build.gradle", "setup.py", "pyproject.toml", "project.godot", "pubspec.yaml" } },
            { "dist", new[] { "package.json", "setup.py", "pyproject.toml", "vite.config.js", "vite.config.ts" } },
        };
        static readonly Regex RegenFile = new Regex(@"\.blend\d+$|\.blend@$|\.tmp$|~$", RegexOptions.IgnoreCase);
        static readonly Regex Marker = new Regex(@"^(package\.json|project\.godot|index\.html|oyna\.html|gdd\.md|readme(\.md|\.txt)?|.*\.(blend|uproject|sln|csproj|unity|godot|tscn|py|mjs|js|html))$", RegexOptions.IgnoreCase);
        static readonly Regex Common = new Regex(@"^(readme\.md|license|\.gitignore|package\.json|package-lock\.json|\.gitattributes|index\.html)\|");
        static readonly HashSet<string> SkipDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "$RECYCLE.BIN", "System Volume Information" };
        const int MaxSigs = 20000;

        public Action<int, string> Progress;
        public volatile bool Cancel;
        public long BigBytes = 200L * 1024 * 1024;

        IFileSource _src;
        ScanResult _r;
        DateTime _lastTick;

        void Tick(string where)
        {
            if (Cancel) throw new OperationCanceledException();
            if ((DateTime.UtcNow - _lastTick).TotalMilliseconds < 250 || Progress == null) return;
            _lastTick = DateTime.UtcNow;
            Progress(_r.FilesSeen, where);
        }

        static bool IsRegenDir(string name, List<Entry> siblings)
        {
            if (!RegenDirs.Contains(name)) return false;
            string[] needs;
            if (!RegenNeeds.TryGetValue(name, out needs)) return true;
            return needs.Any(n => n.StartsWith("*")
                ? siblings.Any(s => s.Name.EndsWith(n.Substring(1), StringComparison.OrdinalIgnoreCase))
                : siblings.Any(s => string.Equals(s.Name, n, StringComparison.OrdinalIgnoreCase)));
        }

        bool IsRepo(string dir) { return _src.Has(dir, ".git"); }

        long[] SizeOnly(string dir)
        {
            long size = 0, files = 0;
            var stack = new Stack<string>(); stack.Push(dir);
            while (stack.Count > 0)
            {
                var d = stack.Pop();
                foreach (var e in _src.List(d))
                {
                    if (e.Link) continue;
                    if (e.Dir) stack.Push(Path.Combine(d, e.Name));
                    else { size += e.Size; files++; _r.FilesSeen++; }
                }
                Tick(d);
            }
            return new[] { size, files };
        }

        Unit NewUnit(string path, string kind)
        {
            var u = new Unit { Id = _r.Units.Count, Path = path, Name = Path.GetFileName(path.TrimEnd('\\', '/')), Kind = kind };
            _r.Units.Add(u);
            return u;
        }

        void AddFile(Unit u, string dir, Entry e)
        {
            _r.FilesSeen++;
            u.Size += e.Size; u.Files++;
            if (e.Mtime > u.Newest) u.Newest = e.Mtime;
            var p = Path.Combine(dir, e.Name);
            if (RegenFile.IsMatch(e.Name))
            {
                u.Regen += e.Size;
                _r.Regen.Add(new Item { Path = p, Kind = "temp", Size = e.Size, Unit = u.Id });
                return;
            }
            if (u.Sigs.Count < MaxSigs) u.Sigs.Add(e.Name.ToLowerInvariant() + "|" + e.Size);
            if (e.Size >= BigBytes) _r.Big.Add(new Item { Path = p, Kind = "file", Size = e.Size, Mtime = e.Mtime, Unit = u.Id });
        }

        /// <summary>Walks one unit. Nested repos (and folders in <paramref name="skip"/>) are left to their own units.</summary>
        void Walk(Unit u, HashSet<string> skip, bool stopAtRepos)
        {
            var stack = new Stack<string>(); stack.Push(u.Path);
            while (stack.Count > 0)
            {
                var d = stack.Pop();
                var ents = _src.List(d);
                foreach (var e in ents)
                {
                    if (e.Link) continue;
                    var p = Path.Combine(d, e.Name);
                    if (!e.Dir) { AddFile(u, d, e); continue; }
                    if (SkipDirs.Contains(e.Name) || (skip != null && skip.Contains(p))) continue;
                    if (e.Name == ".git") { var s = SizeOnly(p); u.GitSize += s[0]; u.Size += s[0]; continue; }
                    if (IsRegenDir(e.Name, ents))
                    {
                        var s = SizeOnly(p);
                        u.Size += s[0]; u.Regen += s[0];
                        _r.Regen.Add(new Item { Path = p, Kind = e.Name, Size = s[0], Unit = u.Id });
                        continue;
                    }
                    if (stopAtRepos && IsRepo(p)) continue;
                    stack.Push(p);
                }
                Tick(d);
            }
        }

        void FindRepos(string dir, List<string> found, int depth)
        {
            if (depth > 12) return;
            var ents = _src.List(dir);
            foreach (var e in ents)
            {
                if (!e.Dir || e.Link || e.Name == ".git" || SkipDirs.Contains(e.Name) || IsRegenDir(e.Name, ents)) continue;
                var p = Path.Combine(dir, e.Name);
                if (IsRepo(p)) found.Add(p);
                FindRepos(p, found, depth + 1);
            }
            Tick(dir);
        }

        /// <summary>A plain holder folder (no project markers, several subfolders) is split into its
        /// subfolders, up to three levels; anything that looks like a project stays whole.</summary>
        List<Unit> Unitize(string dir, int depth)
        {
            var ents = _src.List(dir);
            var subs = ents.Where(e => e.Dir && !e.Link && !SkipDirs.Contains(e.Name)).ToList();
            bool looksProject = ents.Any(e => !e.Dir && Marker.IsMatch(e.Name))
                || (ents.Any(e => e.Name == "Assets") && ents.Any(e => e.Name == "ProjectSettings"));
            var res = new List<Unit>();
            if (depth >= 3 || looksProject || subs.Count(e => !IsRegenDir(e.Name, ents)) < 2)
            {
                var u = NewUnit(dir, "folder"); Walk(u, null, false); res.Add(u); return res;
            }
            var loose = NewUnit(dir, "loose");
            foreach (var e in ents) if (!e.Dir) AddFile(loose, dir, e);
            if (loose.Files > 0) res.Add(loose); else _r.Units.RemoveAt(_r.Units.Count - 1);
            foreach (var e in subs)
            {
                var p = Path.Combine(dir, e.Name);
                if (IsRegenDir(e.Name, ents))
                {
                    var s = SizeOnly(p);
                    var u = NewUnit(p, "folder"); u.Size = u.Regen = s[0];
                    _r.Regen.Add(new Item { Path = p, Kind = e.Name, Size = s[0], Unit = u.Id });
                    res.Add(u); continue;
                }
                res.AddRange(Unitize(p, depth + 1));
            }
            return res;
        }

        // ---------------- git ----------------
        bool _gitMissing;

        string Git(string dir, params string[] args)
        {
            if (_gitMissing) return null;
            try
            {
                var psi = new ProcessStartInfo("git")
                {
                    Arguments = "-c safe.directory=* -C " + Quote(dir) + " " + string.Join(" ", args.Select(a => Quote(a))),
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                psi.EnvironmentVariables["GIT_OPTIONAL_LOCKS"] = "0";     // status must not rewrite the index
                psi.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
                using (var p = Process.Start(psi))
                {
                    p.ErrorDataReceived += (s, e) => { };
                    p.BeginErrorReadLine();
                    var outText = p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(20000)) { try { p.Kill(); } catch { } return null; }
                    return p.ExitCode == 0 ? outText.Trim() : null;
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                _gitMissing = true;
                _r.Errors.Add("git  not found: git state is not shown");
                return null;
            }
            catch { return null; }
        }

        static string Quote(string s) { return "\"" + s.Replace("\"", "\\\"") + "\""; }

        static string[] Lines(string s) { return s == null ? new string[0] : s.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries); }

        static string NormRemote(string u)
        {
            var s = u.Trim().ToLowerInvariant();
            if (s.EndsWith(".git")) s = s.Substring(0, s.Length - 4);
            s = s.TrimEnd('/');
            s = Regex.Replace(s, @"^git@([^:]+):", "$1/");
            s = Regex.Replace(s, @"^[a-z+]+://", "");
            s = Regex.Replace(s, @"^[^@/]+@", "");
            return s;
        }

        GitInfo ReadGit(string dir)
        {
            var g = new GitInfo();
            foreach (var l in Lines(Git(dir, "remote", "-v")))
            {
                var parts = l.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 1 && !g.Remotes.Contains(parts[1])) { g.Remotes.Add(parts[1]); g.RemoteKeys.Add(NormRemote(parts[1])); }
            }
            g.Branch = Git(dir, "rev-parse", "--abbrev-ref", "HEAD");
            g.Readable = g.Branch != null;
            var head = Git(dir, "rev-parse", "--verify", "-q", "HEAD");
            g.NoCommits = string.IsNullOrEmpty(head);
            g.Dirty = Lines(Git(dir, "status", "--porcelain", "--untracked-files=normal")).Length;
            if (!g.NoCommits)
            {
                g.Roots.AddRange(Lines(Git(dir, "rev-list", "--max-parents=0", "HEAD")));
                DateTime d;
                var lc = Git(dir, "log", "-1", "--format=%cI");
                if (lc != null && DateTime.TryParse(lc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out d)) g.LastCommit = d;
                // commits on any local branch that no remote-tracking branch has (as of the last fetch)
                int n;
                if (int.TryParse(Git(dir, "rev-list", "--count", "--branches", "--not", "--remotes"), out n)) g.Unpushed = n;
                g.Stashes = Lines(Git(dir, "stash", "list")).Length;
            }
            return g;
        }

        // ---------------- main ----------------
        public ScanResult Run(List<string> roots, string efuFile)
        {
            var t0 = DateTime.UtcNow;
            _r = new ScanResult();
            _src = new DiskSource(_r.Errors);
            if (!string.IsNullOrEmpty(efuFile) && File.Exists(efuFile))
            {
                if (Progress != null) Progress(0, Path.GetFileName(efuFile));
                try
                {
                    var efu = EfuSource.Load(efuFile);
                    if (efu.Files == 0) _r.Notice = "efu_folders_only";
                    else if (!roots.All(efu.Covers)) _r.Notice = "efu_missing_root";
                    else { _src = efu; _r.Source = "everything"; }
                }
                catch (Exception ex) { _r.Errors.Add(efuFile + "  " + ex.Message); _r.Notice = "efu_unreadable"; }
            }

            foreach (var root in roots)
            {
                List<string> tops;
                if (IsRepo(root)) tops = new List<string> { root };
                else
                {
                    var ents = _src.List(root);
                    tops = ents.Where(e => e.Dir && !e.Link && !SkipDirs.Contains(e.Name)).Select(e => Path.Combine(root, e.Name)).ToList();
                    long loose = 0;
                    foreach (var e in ents) if (!e.Dir)
                    {
                        loose += e.Size;
                        if (e.Size >= BigBytes) _r.Big.Add(new Item { Path = Path.Combine(root, e.Name), Kind = "file", Size = e.Size, Mtime = e.Mtime });
                    }
                    if (loose > 0) _r.Tops.Add(new Item { Path = root, Kind = "loose", Size = loose });
                }
                foreach (var top in tops)
                {
                    var repos = new List<string>();
                    bool topIsRepo = IsRepo(top);
                    if (topIsRepo) repos.Add(top);
                    FindRepos(top, repos, 0);
                    var entry = new Item { Path = top, Kind = "top" };
                    if (repos.Count == 0)
                        foreach (var u in Unitize(top, 0)) entry.Size += u.Size;
                    else
                    {
                        var repoSet = new HashSet<string>(repos, StringComparer.OrdinalIgnoreCase);
                        foreach (var rp in repos)
                        {
                            var u = NewUnit(rp, "git");
                            Walk(u, null, true);
                            if (Progress != null) Progress(_r.FilesSeen, rp + "  (git)");
                            u.Git = ReadGit(rp);
                            entry.Size += u.Size;
                        }
                        if (!topIsRepo)
                        {
                            var rest = NewUnit(top, "loose");
                            Walk(rest, repoSet, false);
                            if (rest.Files > 0) entry.Size += rest.Size; else _r.Units.RemoveAt(_r.Units.Count - 1);
                        }
                    }
                    _r.Tops.Add(entry);
                }
            }

            GroupCopies();
            Suggest();
            _r.Tops = _r.Tops.OrderByDescending(x => x.Size).ToList();
            _r.Regen = _r.Regen.OrderByDescending(x => x.Size).ToList();
            _r.Big = _r.Big.OrderByDescending(x => x.Size).Take(100).ToList();
            _r.Scanned = _r.Tops.Sum(x => x.Size);
            _r.RegenBytes = _r.Regen.Sum(x => x.Size);
            _r.DeleteBytes = _r.Units.Where(u => u.Action == "delete").Sum(u => u.Size);
            _r.ArchiveBytes = _r.Units.Where(u => u.Action == "archive").Sum(u => u.Size);
            _r.PushCount = _r.Units.Count(u => u.Action == "push");
            _r.Took = DateTime.UtcNow - t0;
            return _r;
        }

        // ---------------- grouping ----------------
        int[] _parent;
        Dictionary<long, string> _why;

        int Find(int i) { while (_parent[i] != i) { _parent[i] = _parent[_parent[i]]; i = _parent[i]; } return i; }
        static long PairKey(int a, int b) { return a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a; }

        void Join(int a, int b, string reason)
        {
            int ra = Find(a), rb = Find(b);
            if (ra != rb) _parent[ra] = rb;
            var k = PairKey(a, b);
            if (!_why.ContainsKey(k)) _why[k] = reason;
        }

        void GroupCopies()
        {
            var units = _r.Units;
            _parent = Enumerable.Range(0, units.Count).ToArray();
            _why = new Dictionary<long, string>();

            var byKey = new Dictionary<string, int>();
            foreach (var u in units.Where(x => x.Git != null))
            {
                foreach (var k in u.Git.RemoteKeys) { int o; if (byKey.TryGetValue("r:" + k, out o)) Join(o, u.Id, "same_remote"); else byKey["r:" + k] = u.Id; }
                foreach (var k in u.Git.Roots) { int o; if (byKey.TryGetValue("c:" + k, out o)) Join(o, u.Id, "same_root"); else byKey["c:" + k] = u.Id; }
            }

            // File name + size overlap through an inverted index; ignores very common names.
            var sigSets = units.Select(u => new HashSet<string>(u.Sigs.Where(s => !Common.IsMatch(s)))).ToList();
            var index = new Dictionary<string, List<int>>();
            for (int i = 0; i < units.Count; i++)
                foreach (var s in sigSets[i]) { List<int> l; if (!index.TryGetValue(s, out l)) index[s] = l = new List<int>(); l.Add(i); }
            var overlap = new Dictionary<long, int>();
            foreach (var ids in index.Values)
            {
                if (ids.Count < 2 || ids.Count > 50) continue;
                for (int i = 0; i < ids.Count; i++)
                    for (int j = i + 1; j < ids.Count; j++)
                    {
                        var k = PairKey(ids[i], ids[j]); int n; overlap.TryGetValue(k, out n); overlap[k] = n + 1;
                    }
            }
            var contained = new Dictionary<long, double>();   // (small, big) -> share of small found in big
            foreach (var kv in overlap)
            {
                int a = (int)(kv.Key >> 32), b = (int)(kv.Key & 0xffffffff), n = kv.Value;
                if (n < 5) continue;
                int A = sigSets[a].Count, B = sigSets[b].Count;
                // two repos that point at different GitHub repos are related projects, not copies
                GitInfo ga = units[a].Git, gb = units[b].Git;
                if (ga != null && gb != null && ga.RemoteKeys.Count > 0 && gb.RemoteKeys.Count > 0
                    && !ga.RemoteKeys.Intersect(gb.RemoteKeys).Any() && !ga.Roots.Intersect(gb.Roots).Any()) continue;
                double minR = (double)n / Math.Min(A, B), jac = (double)n / (A + B - n);
                if (minR >= 0.8 || jac >= 0.5)
                {
                    Join(a, b, "same_files");
                    int small = A <= B ? a : b, big = small == a ? b : a;
                    contained[((long)small << 32) | (uint)big] = minR;
                }
            }

            foreach (var g in units.GroupBy(u => Find(u.Id)).Where(x => x.Count() > 1))
            {
                var us = g.ToList();
                // keeper: the most complete copy (clearly more content wins), otherwise the newest
                us.Sort((x, y) =>
                {
                    double sx = x.Content + x.Sigs.Count, sy = y.Content + y.Sigs.Count;
                    double big = Math.Max(Math.Max(sx, sy), 1);
                    if (Math.Abs(sx - sy) / big > 0.05) return sy.CompareTo(sx);
                    return y.LastActivity.CompareTo(x.LastActivity);
                });
                var grp = new Group { Id = _r.Groups.Count, Units = us, Keeper = us[0], Size = us.Sum(u => u.Size) };
                foreach (var a in us) foreach (var b in us)
                    { string w; if (a.Id < b.Id && _why.TryGetValue(PairKey(a.Id, b.Id), out w)) grp.Reasons.Add(w); }
                foreach (var u in us)
                {
                    u.Group = grp.Id; u.Keeper = u == grp.Keeper;
                    double c;
                    if (contained.TryGetValue(((long)u.Id << 32) | (uint)grp.Keeper.Id, out c)) u.Contained = (int)Math.Round(c * 100);
                }
                _r.Groups.Add(grp);
            }
        }

        // ---------------- suggestions ----------------
        void Suggest()
        {
            var now = DateTime.UtcNow;
            foreach (var u in _r.Units)
            {
                var g = u.Git;
                double age = (now - u.LastActivity).TotalDays;
                string a, n;
                if (u.Kind == "loose") { a = "keep"; n = Loc("n_loose"); }
                else if (g != null)
                {
                    if (!g.Readable) { a = "keep"; n = Loc("n_git_unreadable"); }
                    else if (g.NoCommits) { a = "push"; n = Loc("n_no_commits"); }
                    else if (g.Remotes.Count == 0) { a = "push"; n = Loc("n_no_remote"); }
                    else if (g.Dirty > 0 || g.Unpushed != 0 || g.Stashes > 0)
                    {
                        a = "push";
                        var parts = new List<string>();
                        if (g.Dirty > 0) parts.Add(Loc("n_dirty", g.Dirty));
                        if (g.Unpushed > 0) parts.Add(Loc("n_unpushed", g.Unpushed));
                        if (g.Unpushed < 0) parts.Add(Loc("n_unpushed_unknown"));
                        if (g.Stashes > 0) parts.Add(Loc("n_stash", g.Stashes));
                        n = string.Join(", ", parts);
                    }
                    else if (u.Group >= 0 && !u.Keeper) { a = "delete"; n = Loc("n_pushed_copy"); }
                    else if (age > 180) { a = "delete"; n = Loc("n_pushed_old", (int)age); }
                    else { a = "keep"; n = Loc("n_pushed_recent"); }
                }
                else
                {
                    if (u.Group >= 0 && !u.Keeper && u.Contained >= 95) { a = "delete"; n = Loc("n_contained", u.Contained); }
                    else if (u.Group >= 0 && !u.Keeper) { a = "archive"; n = Loc("n_differs"); }
                    else if (age > 180 && age < 36500) { a = "archive"; n = Loc("n_old", (int)age); }
                    else { a = "keep"; n = Loc("n_recent"); }
                }
                if (u.Regen > 0 && u.Regen >= u.Size / 2 && a == "keep") n += " " + Loc("n_mostly_regen");
                u.Action = a; u.Note = n;
            }
        }

        static string Loc(string k, params object[] a) { return DevSuite.Loc.S(k, a); }
    }
}
