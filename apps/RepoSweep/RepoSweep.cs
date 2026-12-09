// ============================================================================
//  RepoSweep - finds copies of the same project across your folders and
//  shows what can be cleared. Clearing happens only after the user picks items
//  and confirms, and only to the Recycle Bin; the scan itself only reads.
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using DevSuite;

[assembly: AssemblyTitle("RepoSweep")]
[assembly: AssemblyDescription("Find copies of the same project and what is safe to clear")]
[assembly: AssemblyProduct("DevSuite")]
[assembly: AssemblyCompany("Enes Aksu")]
[assembly: AssemblyCopyright("Copyright (c) 2026 Enes Aksu")]
[assembly: AssemblyVersion("0.9.0.0")]
[assembly: AssemblyFileVersion("0.9.0.0")]
[assembly: ComVisible(false)]

namespace RepoSweep
{
    class MainWindow : Form
    {
        Shell _ui;
        FilterBar _view;
        Label _source;
        UiButton _scan;
        readonly List<string> _roots = new List<string>();
        string _efu;
        ScanResult _result;
        Scanner _running;
        UiButton _recycle;
        readonly HashSet<string> _picked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public MainWindow()
        {
            Palette.Load();
            AddStrings();

            _ui = new Shell(this, Loc.S("app"), Loc.S("sub"), 1120, 760);
            _ui.ThemeButton();
            _ui.TopRight(new UiButton(Loc.S("add"), ButtonKind.Secondary)).Click += (s, e) => PickFolder();
            _scan = _ui.TopRight(new UiButton(Loc.S("scan"), ButtonKind.Primary));
            _scan.Click += (s, e) => { if (_running != null) _running.Cancel = true; else StartScan(); };
            _recycle = _ui.TopRight(new UiButton(Loc.S("recycle_none"), ButtonKind.Danger));
            _recycle.Click += (s, e) => MoveToRecycle();
            _recycle.Visible = false;

            _view = new FilterBar { Location = new Point(Dpi.Px(Space.Edge + 4), Dpi.Px(11)) };
            BuildChips(false);
            _view.Changed += (s, e) => Populate();
            _ui.Toolbar.Controls.Add(_view);

            _source = new Label { AutoSize = true, ForeColor = Palette.TextMuted, Font = Fonts.Small, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            _ui.Toolbar.Controls.Add(_source);
            Resize += (s, e) => PlaceSource();
            _source.TextChanged += (s, e) => PlaceSource();

            AllowDrop = true;
            DragEnter += OnDragEnter;
            DragDrop += OnDragDrop;
            EnableDrop(_ui.Header); EnableDrop(_ui.Toolbar);

            _efu = FindEfu();
            Palette.Changed += (s, e) => Populate();
            Shown += (s, e) =>
            {
                foreach (var a in Environment.GetCommandLineArgs().Skip(1)) AddPath(a);
                Populate();
            };
        }

        /// <summary>Before a scan the list shows the chosen folders; after it, the summary first.</summary>
        void BuildChips(bool scanned)
        {
            var folders = new FilterBar.Chip { Key = "folders", Label = Loc.S("v_folders") };
            var chips = new List<FilterBar.Chip>();
            if (!scanned) chips.Add(folders);
            else
            {
                chips.Add(new FilterBar.Chip { Key = "summary", Label = Loc.S("v_summary") });
                chips.Add(new FilterBar.Chip { Key = "delete", Label = Loc.S("v_delete"), Tint = Palette.Danger });
                chips.Add(new FilterBar.Chip { Key = "push", Label = Loc.S("v_push"), Tint = Palette.Warning });
                chips.Add(new FilterBar.Chip { Key = "all", Label = Loc.S("v_all") });
                chips.Add(folders);
            }
            _view.Build(chips.ToArray());
        }

        void PlaceSource()
        {
            int w = Math.Max(_source.Width, _source.PreferredSize.Width);
            _source.Location = new Point(_ui.Toolbar.Width - w - Dpi.Px(Space.Edge), Dpi.Px(20));
        }

        // ---------------- folders in ----------------
        static string FindEfu()
        {
            try
            {
                return new DirectoryInfo(Application.StartupPath).GetFiles("*.efu")
                    .OrderByDescending(f => f.LastWriteTimeUtc).Select(f => f.FullName).FirstOrDefault();
            }
            catch { return null; }
        }

        void AddPath(string p)
        {
            if (string.IsNullOrEmpty(p)) return;
            p = p.Trim().Trim('"');
            if (p.EndsWith(".efu", StringComparison.OrdinalIgnoreCase) && File.Exists(p)) { _efu = p; return; }
            if (!Directory.Exists(p)) return;
            p = Path.GetFullPath(p);
            if (!_roots.Any(r => string.Equals(r, p, StringComparison.OrdinalIgnoreCase))) _roots.Add(p);
        }

        void PickFolder()
        {
            using (var d = new FolderBrowserDialog { Description = Loc.S("pick"), ShowNewFolderButton = false })
                if (d.ShowDialog(this) == DialogResult.OK) { AddPath(d.SelectedPath); ShowView("folders"); }
        }

        void EnableDrop(Control c)
        {
            c.AllowDrop = true;
            c.DragEnter -= OnDragEnter; c.DragEnter += OnDragEnter;
            c.DragDrop -= OnDragDrop; c.DragDrop += OnDragDrop;
            foreach (Control k in c.Controls) EnableDrop(k);
        }

        void OnDragEnter(object sender, DragEventArgs e)
        {
            e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) && _running == null ? DragDropEffects.Link : DragDropEffects.None;
        }

        void OnDragDrop(object sender, DragEventArgs e)
        {
            var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths == null) return;
            foreach (var p in paths) AddPath(p);
            ShowView("folders");
        }

        void ShowView(string key) { Populate(); }

        // ---------------- scan ----------------
        void StartScan()
        {
            if (_roots.Count == 0) { PickFolder(); if (_roots.Count == 0) return; }
            var sc = new Scanner();
            _running = sc;
            _scan.Text = Loc.S("stop"); _scan.FitToText();
            _ui.Bar.Value = 0.02; _ui.Bar.Invalidate();
            var roots = _roots.ToList();
            var efu = _efu;
            double pulse = 0;
            sc.Progress = (n, where) => BeginInvoke(new Action(() =>
            {
                pulse = pulse >= 0.95 ? 0.05 : pulse + 0.03;
                _ui.Bar.Value = pulse; _ui.Bar.Invalidate();
                _ui.FooterLeft.Text = Loc.S("scanning", n.ToString("N0"), Shorten(where, 90));
            }));
            var t = new Thread(() =>
            {
                ScanResult r = null; Exception err = null;
                try { r = sc.Run(roots, efu); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { err = ex; }
                BeginInvoke(new Action(() => Done(r, err)));
            });
            t.IsBackground = true;
            t.Start();
        }

        void Done(ScanResult r, Exception err)
        {
            _running = null;
            _scan.Text = Loc.S("scan"); _scan.FitToText();
            _ui.Bar.Value = 0; _ui.Bar.Invalidate();
            if (err != null) { MessageBox.Show(this, err.Message, Loc.S("error"), MessageBoxButtons.OK, MessageBoxIcon.Error); }
            if (r == null) { _ui.FooterLeft.Text = Loc.S("stopped"); return; }
            _result = r;
            _picked.Clear();
            Report.Write("RepoSweep", ToReport(r, _roots), Report.DefaultPath("RepoSweep"));
            _view.Build();          // reset the selection to the first chip
            BuildChips(true);
            Populate();
        }

        static string Shorten(string s, int max)
        {
            if (s == null || s.Length <= max) return s ?? "";
            return "..." + s.Substring(s.Length - max + 3);
        }

        static string FormatSize(long b)
        {
            if (b >= 1L << 30) return (b / 1073741824.0).ToString("0.0") + " GB";
            if (b >= 1L << 20) return (b / 1048576.0).ToString("0") + " MB";
            if (b >= 1L << 10) return (b / 1024.0).ToString("0") + " KB";
            return b + " B";
        }

        static Color ActionColor(string a)
        {
            switch (a)
            {
                case "delete": return Palette.Danger;
                case "push": return Palette.Warning;
                case "archive": return Palette.Info;
                default: return Palette.Success;
            }
        }

        // ---------------- views ----------------
        void Populate()
        {
            var rows = new List<Row>();
            string view = _view.Selected;
            if (_result == null || view == "folders") rows.AddRange(FolderRows());
            else if (view == "summary") rows.AddRange(SummaryRows());
            else if (view == "delete") rows.AddRange(DeleteRows());
            else if (view == "push") rows.AddRange(PushRows());
            else
            {
                var order = new Dictionary<string, int> { { "push", 0 }, { "delete", 1 }, { "archive", 2 }, { "keep", 3 } };
                long max = Math.Max(1, _result.Units.Count == 0 ? 1 : _result.Units.Max(u => u.Size));
                foreach (var u in _result.Units.OrderBy(u => order[u.Action]).ThenByDescending(u => u.Size)) rows.Add(UnitRow(u, max));
            }

            if (_result != null)
            {
                var r = _result;
                _view.SetCounts(new Dictionary<string, int>
                {
                    { "folders", _roots.Count },
                    { "delete", Candidates().Count },
                    { "push", r.Units.Count(u => u.Action == "push") },
                    { "all", r.Units.Count },
                });
                _ui.FooterLeft.Text = Loc.S("summary", FormatSize(r.Scanned), FormatSize(r.RegenBytes), FormatSize(r.DeleteBytes), r.PushCount, r.Groups.Count);
                _ui.FooterRight.Text = Loc.S("took", (int)r.Took.TotalSeconds, Loc.S(r.Source == "everything" ? "src_everything" : "src_disk"))
                    + (r.Errors.Count > 0 ? "  ·  " + Loc.S("errors", r.Errors.Count) : "")
                    + "  ·  " + Loc.S("fetch_note");
            }
            else
            {
                _view.SetCounts(new Dictionary<string, int> { { "folders", _roots.Count } });
                _ui.FooterLeft.Text = _roots.Count == 0 ? "" : Loc.S("empty_hint_scan");
            }
            UpdateRecycle();

            string notice = _result != null && _result.Notice != null ? Loc.S(_result.Notice) : null;
            _source.ForeColor = notice != null ? Palette.Warning : Palette.TextMuted;
            _source.Text = notice ?? (_efu != null ? Loc.S("efu_use", Path.GetFileName(_efu)) : Loc.S("efu_none"));

            bool noFolders = _roots.Count == 0 && (_result == null || view == "folders");
            _ui.Populate(rows, new EmptyState
            {
                Glyph = noFolders ? "+" : "○",
                Title = noFolders ? Loc.S("drop_title") : Loc.S("empty"),
                Hint = noFolders ? Loc.S("drop_hint") : ""
            });
            EnableDrop(_ui.List);
        }

        void Go(string view) { _view.Select(view); }

        IEnumerable<Row> SummaryRows()
        {
            var r = _result;
            var cands = Candidates();
            long free = cands.Sum(c => c.Size);
            var head = new Row
            {
                Title = free > 0 ? Loc.S("sum_title", FormatSize(free)) : Loc.S("sum_none"),
                Subtitle = Loc.S("sum_sub", FormatSize(r.Scanned), _roots.Count, (int)r.Took.TotalSeconds),
                StatusColor = free > 0 ? Palette.Success : Palette.TextMuted
            };
            if (free > 0) head.AddAction(Loc.S("v_delete"), ButtonKind.Primary, () => Go("delete"), true);
            yield return head;

            foreach (var c in cands.Take(3))
            {
                var path = c.Path;
                var row = new Row { Title = Loc.S("do_go", c.Name), Subtitle = c.Why, RightValue = FormatSize(c.Size), RightColor = Palette.Danger, StatusColor = Palette.Danger };
                row.AddAction(Loc.S("show"), ButtonKind.Ghost, () => Reveal(path, true));
                yield return row;
            }

            var push = r.Units.Where(u => u.Action == "push").OrderByDescending(u => u.Size).ToList();
            if (push.Count > 0)
            {
                var ph = new Row { Title = Loc.S("sum_push", push.Count), Subtitle = Loc.S("sum_push_sub"), StatusColor = Palette.Warning };
                ph.AddAction(Loc.S("v_push"), ButtonKind.Secondary, () => Go("push"), true);
                yield return ph;
                foreach (var u in push.Take(3))
                {
                    var path = u.Path;
                    var row = new Row { Title = Loc.S("do_push", u.Name), Subtitle = u.Note, RightValue = FormatSize(u.Size), RightColor = Palette.Warning, StatusColor = Palette.Warning };
                    row.AddAction(Loc.S("show"), ButtonKind.Ghost, () => Reveal(path, false));
                    yield return row;
                }
            }

            // How the judgement is made, one rule per row.
            foreach (var k in new[] { "1", "2", "3", "4" })
                yield return new Row { Title = Loc.S("how_t" + k), Subtitle = Loc.S("how_" + k), StatusColor = Palette.Info };
        }

        IEnumerable<Row> DeleteRows()
        {
            var cands = Candidates();
            long max = Math.Max(1, cands.Count == 0 ? 1 : cands.Max(c => c.Size));
            if (cands.Count > 0)
            {
                var head = new Row { Title = Loc.S("pick_head", cands.Count, FormatSize(cands.Sum(c => c.Size))), Subtitle = Loc.S("pick_head_sub"), StatusColor = Palette.Danger };
                head.AddAction(Loc.S("pick_none"), ButtonKind.Ghost, () => { _picked.Clear(); Populate(); }, true);
                head.AddAction(Loc.S("pick_all"), ButtonKind.Secondary, () => { foreach (var c in cands) _picked.Add(c.Path); Populate(); }, true);
                yield return head;
            }
            foreach (var c in cands) yield return PickRow(c, max);
        }

        IEnumerable<Row> PushRows()
        {
            var push = _result.Units.Where(u => u.Action == "push").OrderByDescending(u => u.Size).ToList();
            if (push.Count > 0) yield return new Row { Title = Loc.S("push_head"), Subtitle = Loc.S("push_head_sub"), StatusColor = Palette.Warning };
            long max = Math.Max(1, push.Count == 0 ? 1 : push.Max(u => u.Size));
            foreach (var u in push) yield return UnitRow(u, max);
        }

        Row PickRow(Cand c, long max)
        {
            bool on = _picked.Contains(c.Path);
            var r = new Row
            {
                Title = c.Name,
                Subtitle = c.Why + "   ·   " + c.Path,
                RightValue = FormatSize(c.Size),
                RightColor = Palette.Danger,
                Ratio = (double)c.Size / max,
                StatusColor = on ? Palette.Danger : Color.Empty
            };
            r.Badges.Add(Loc.S(c.Rebuild ? "b_rebuild" : "b_copy")); r.BadgeColors.Add(c.Rebuild ? Palette.Info : Palette.Danger);
            var path = c.Path;
            UiButton b = null;
            b = r.AddAction(Loc.S(on ? "picked_row" : "pick_row"), ButtonKind.Secondary, () =>
            {
                bool now = !_picked.Remove(path);
                if (now) _picked.Add(path);
                b.Text = Loc.S(now ? "picked_row" : "pick_row");
                r.StatusColor = now ? Palette.Danger : Color.Empty;
                r.Invalidate();
                UpdateRecycle();
            }, true);
            r.AddAction(Loc.S("show"), ButtonKind.Ghost, () => Reveal(path, true));
            return r;
        }

        IEnumerable<Row> FolderRows()
        {
            foreach (var p in _roots.ToList())
            {
                var path = p;
                var r = new Row { Title = Path.GetFileName(path.TrimEnd('\\')) ?? path, Subtitle = path };
                if (string.IsNullOrEmpty(r.Title)) r.Title = path;
                r.AddAction(Loc.S("remove"), ButtonKind.Ghost, () => { _roots.Remove(path); Populate(); });
                r.AddAction(Loc.S("reveal"), ButtonKind.Ghost, () => Reveal(path, false));
                yield return r;
            }
            if (_efu != null && _roots.Count > 0)
            {
                var r = new Row { Title = Loc.S("efu_row"), Subtitle = _efu, Dim = true };
                try { r.Badges.Add(File.GetLastWriteTime(_efu).ToString("g")); r.BadgeColors.Add(Palette.TextMuted); } catch { }
                r.AddAction(Loc.S("remove"), ButtonKind.Ghost, () => { _efu = null; Populate(); });
                yield return r;
            }
        }

        Row UnitRow(Unit u, long max)
        {
            var gi = u.Git;
            string gitText = gi == null ? Loc.S("no_git")
                : Loc.S("git_line", gi.Remotes.Count > 0 ? gi.Remotes[0] : "-", gi.Branch ?? "?");
            var r = new Row
            {
                Title = u.Name,
                Subtitle = Why(u) + "   ·   " + u.Path,
                RightValue = FormatSize(u.Size),
                RightColor = ActionColor(u.Action),
                Ratio = (double)u.Size / max,
                Dim = u.Action == "keep"
            };
            r.Badges.Add(Loc.S("a_" + u.Action)); r.BadgeColors.Add(ActionColor(u.Action));
            if (u.Keeper) { r.Badges.Add(Loc.S("keeper")); r.BadgeColors.Add(Palette.Success); }
            r.Badges.Add(gitText); r.BadgeColors.Add(Palette.TextMuted);
            if (u.LastActivity > DateTime.MinValue) { r.Badges.Add(u.LastActivity.ToLocalTime().ToString("yyyy-MM-dd")); r.BadgeColors.Add(Palette.TextMuted); }
            var path = u.Path;
            r.AddAction(Loc.S("show"), ButtonKind.Ghost, () => Reveal(path, false));
            return r;
        }

        // ---------------- clearing (window only, always confirmed, Recycle Bin) ----------------
        class Cand { public string Path, Name, Why; public long Size; public bool Rebuild; }

        /// <summary>What may go to the Recycle Bin: copies the scan marked as safe, and rebuildable
        /// folders. Anything with changed files or unpushed commits is never offered.</summary>
        List<Cand> Candidates()
        {
            var list = new List<Cand>();
            if (_result == null) return list;
            foreach (var u in _result.Units.Where(x => x.Action == "delete"))
                list.Add(new Cand { Path = u.Path, Name = u.Name, Size = u.Size, Why = Why(u) });
            foreach (var it in _result.Regen)
            {
                if (list.Any(c => Under(it.Path, c.Path))) continue;     // already inside a copy that can go
                list.Add(new Cand { Path = it.Path, Name = Path.GetFileName(it.Path), Size = it.Size, Rebuild = true, Why = Loc.S("why_regen", it.Kind) });
            }
            return list.Where(c => InsideRoots(c.Path)).OrderByDescending(c => c.Size).ToList();
        }

        string Why(Unit u)
        {
            string w = u.Note ?? "";
            if (u.Group >= 0 && !u.Keeper)
            {
                var g = _result.Groups.FirstOrDefault(x => x.Id == u.Group);
                if (g != null && g.Keeper != null && g.Keeper != u)
                    w = Loc.S("why_copy_of", g.Keeper.Name, string.Join(", ", g.Reasons.Select(x => Loc.S("r_" + x)))) + " " + w;
            }
            if (w.Length == 0) w = Loc.S("a_keep_why");
            return w.Trim();
        }

        static string Norm(string p) { return p.TrimEnd('\\', '/').Replace('/', '\\'); }

        static bool Under(string child, string parent)
        {
            string c = Norm(child), p = Norm(parent);
            return c.Length > p.Length && c.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Only something strictly inside a chosen folder can ever be cleared, never the folder itself.</summary>
        bool InsideRoots(string path) { return _roots.Any(r => Under(path, r)); }

        List<Cand> Picked()
        {
            var sel = Candidates().Where(c => _picked.Contains(c.Path)).ToList();
            return sel.Where(c => !sel.Any(o => o != c && Under(c.Path, o.Path))).ToList();
        }

        void UpdateRecycle()
        {
            if (_recycle == null) return;
            _recycle.Visible = _result != null && Candidates().Count > 0;
            var sel = Picked();
            _recycle.Enabled = sel.Count > 0 && _running == null;
            _recycle.Text = sel.Count > 0 ? Loc.S("recycle_n", sel.Count, FormatSize(sel.Sum(c => c.Size))) : Loc.S("recycle_none");
        }

        void MoveToRecycle()
        {
            var sel = Picked();
            if (sel.Count == 0 || _running != null) return;
            long total = sel.Sum(c => c.Size);
            var sb = new System.Text.StringBuilder();
            sb.AppendLine(Loc.S("confirm_head", sel.Count, FormatSize(total)));
            sb.AppendLine();
            foreach (var c in sel.Take(15)) sb.AppendLine("\u2022  " + FormatSize(c.Size) + "   " + c.Path);
            if (sel.Count > 15) sb.AppendLine(Loc.S("confirm_more", sel.Count - 15));
            sb.AppendLine();
            sb.Append(Loc.S("confirm_tail"));
            if (MessageBox.Show(this, sb.ToString(), Loc.S("confirm_title"), MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

            _recycle.Enabled = false; _scan.Enabled = false;
            var done = new List<Cand>();
            var failed = new List<string>();
            // The shell's Recycle Bin call wants an STA thread. AllDialogs lets Windows itself ask
            // before anything too large for the bin would be deleted for good.
            var t = new Thread(() =>
            {
                foreach (var c in sel)
                {
                    try
                    {
                        if (!InsideRoots(c.Path)) { failed.Add(c.Path); continue; }
                        if (Directory.Exists(c.Path))
                        {
                            if ((new DirectoryInfo(c.Path).Attributes & FileAttributes.ReparsePoint) != 0) { failed.Add(c.Path); continue; }
                            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(c.Path,
                                Microsoft.VisualBasic.FileIO.UIOption.AllDialogs,
                                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
                                Microsoft.VisualBasic.FileIO.UICancelOption.DoNothing);
                            if (Directory.Exists(c.Path)) failed.Add(c.Path); else done.Add(c);
                        }
                        else if (File.Exists(c.Path))
                        {
                            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(c.Path,
                                Microsoft.VisualBasic.FileIO.UIOption.AllDialogs,
                                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
                                Microsoft.VisualBasic.FileIO.UICancelOption.DoNothing);
                            if (File.Exists(c.Path)) failed.Add(c.Path); else done.Add(c);
                        }
                        else done.Add(c);
                    }
                    catch (Exception ex) { failed.Add(c.Path + "  " + ex.Message); }
                }
                BeginInvoke(new Action(() => AfterRecycle(done, failed)));
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
        }

        void AfterRecycle(List<Cand> done, List<string> failed)
        {
            _scan.Enabled = true;
            foreach (var c in done)
            {
                _picked.Remove(c.Path);
                _result.Units.RemoveAll(u => string.Equals(u.Path, c.Path, StringComparison.OrdinalIgnoreCase) || Under(u.Path, c.Path));
                _result.Regen.RemoveAll(x => string.Equals(x.Path, c.Path, StringComparison.OrdinalIgnoreCase) || Under(x.Path, c.Path));
            }
            var msg = new System.Text.StringBuilder();
            msg.AppendLine(Loc.S("recycled", done.Count, FormatSize(done.Sum(c => c.Size))));
            if (failed.Count > 0)
            {
                msg.AppendLine();
                msg.AppendLine(Loc.S("recycle_failed", failed.Count));
                foreach (var f in failed.Take(10)) msg.AppendLine(f);
            }
            Report.Write("RepoSweep", ToReport(_result, _roots), Report.DefaultPath("RepoSweep"));
            Populate();
            MessageBox.Show(this, msg.ToString(), Loc.S("confirm_title"), MessageBoxButtons.OK, failed.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }


        static void Reveal(string path, bool select)
        {
            // Opening Explorer changes nothing on disk.
            try { Process.Start("explorer.exe", select ? "/select,\"" + path + "\"" : "\"" + path + "\""); } catch { }
        }

        static void AddStrings()
        {
            Loc.Add(new Dictionary<string, string>
            {
                { "app", "RepoSweep" },
                { "sub", "Finds copies of the same project and what can be cleared safely." },
                { "scan", "Scan" },
                { "stop", "Stop" },
                { "add", "Add folder" },
                { "remove", "Remove" },
                { "pick", "Choose a folder to scan" },
                { "v_folders", "Folders" },
                { "v_copies", "Copies" },
                { "v_push", "Push first" },
                { "v_delete", "Can go" },
                { "v_regen", "Rebuildable" },
                { "v_big", "Big files" },
                { "v_all", "All" },
                { "drop_title", "Drop folders here" },
                { "drop_hint", "Or press Add folder. An Everything file list (.efu) can be dropped here too." },
                { "efu_row", "Everything file list" },
                { "efu_none", "Own scan (no Everything list)" },
                { "efu_use", "Everything list: {0}" },
                { "efu_folders_only", "The Everything list holds only folders, no files. Set the filter to Everything/All and export again. Scanned the disk instead." },
                { "efu_missing_root", "A chosen folder is not in the Everything list. Scanned the disk instead." },
                { "efu_unreadable", "The Everything list could not be read. Scanned the disk instead." },
                { "scanning", "{0} files  {1}" },
                { "stopped", "Scan stopped." },
                { "summary", "{0} scanned  ·  {1} rebuildable  ·  {2} could go  ·  {3} to push first  ·  {4} copy groups" },
                { "took", "{0} s  ·  {1}" },
                { "src_disk", "read from disk" },
                { "src_everything", "read from the Everything list" },
                { "errors", "{0} places could not be read" },
                { "empty", "Nothing in this view" },
                { "empty_hint_scan", "Press Scan to look at the folders." },
                { "group", "{0} copies of {1}" },
                { "r_same_remote", "same GitHub address" },
                { "r_same_root", "same first commit" },
                { "r_same_files", "mostly the same files" },
                { "keeper", "newest / fullest" },
                { "in_keeper", "{0}% in the keeper" },
                { "a_keep", "Keep" },
                { "a_delete", "Can go" },
                { "a_push", "Push first" },
                { "a_archive", "Archive" },
                { "no_git", "no git" },
                { "git_line", "{0}  ·  {1}" },
                { "n_loose", "Loose files in a holder folder; look at them one by one." },
                { "n_git_unreadable", "Git could not be read; check it by hand." },
                { "n_no_commits", "A repository with no commits yet." },
                { "n_no_remote", "No GitHub address: it exists only on this computer." },
                { "n_dirty", "{0} changed files" },
                { "n_unpushed", "{0} commits not pushed" },
                { "n_unpushed_unknown", "push state unknown" },
                { "n_stash", "{0} stashes" },
                { "n_pushed_copy", "All on GitHub, no local changes; another copy of it stays." },
                { "n_pushed_old", "All on GitHub; untouched for {0} days. It can be cloned again." },
                { "n_pushed_recent", "All on GitHub, used recently." },
                { "n_contained", "{0}% of its files are in the keeper." },
                { "n_differs", "Looks like another copy but differs: compare, then archive." },
                { "n_old", "Untouched for {0} days; could be archived." },
                { "n_recent", "Used recently." },
                { "n_mostly_regen", "Most of its size is rebuildable." },
                { "fetch_note", "Push state is as of each repository's last fetch." },
                { "v_summary", "Summary" },
                { "sum_title", "{0} can be cleared safely" },
                { "sum_sub", "{0} looked at in {1} folders, {2} s. Nothing changes until you pick items and confirm." },
                { "sum_none", "Nothing to clear safely was found" },
                { "sum_push", "{0} projects have work that is not on GitHub yet" },
                { "sum_push_sub", "Push them first; until then they are never offered for clearing." },
                { "do_go", "Can go: {0}" },
                { "do_push", "Push first: {0}" },
                { "show", "Show" },
                { "how_t1", "How copies are found" },
                { "how_1", "Same GitHub address, same first commit, or mostly the same files. The fullest or newest copy is kept." },
                { "how_t2", "What can go" },
                { "how_2", "An extra copy whose files are all in the kept one, or one that is fully on GitHub." },
                { "how_t3", "Rebuildable" },
                { "how_3", "node_modules, build output, engine caches: an install or a build brings them back." },
                { "how_t4", "Never offered" },
                { "how_4", "Anything with changed files or commits that are not on GitHub yet." },
                { "why_copy_of", "Same project as {0} ({1}), which is kept." },
                { "why_regen", "Rebuildable ({0}): an install or a build brings it back." },
                { "b_copy", "extra copy" },
                { "b_rebuild", "rebuildable" },
                { "pick_row", "\u2610  Select" },
                { "picked_row", "\u2611  Select" },
                { "pick_all", "Select all" },
                { "pick_none", "Clear selection" },
                { "pick_head", "{0} items can go, {1} in total" },
                { "pick_head_sub", "Select what you want gone, then press the red button at the top. They go to the Recycle Bin." },
                { "push_head", "Not on GitHub yet" },
                { "push_head_sub", "These hold work that exists only on this computer. They cannot be cleared from here; push or commit them first." },
                { "recycle_none", "Move to Recycle Bin" },
                { "recycle_n", "Move {0} to Recycle Bin ({1})" },
                { "confirm_title", "Move to Recycle Bin" },
                { "confirm_head", "{0} items, {1}, will be moved to the Recycle Bin:" },
                { "confirm_more", "...and {0} more" },
                { "confirm_tail", "You can restore them from the Recycle Bin. If something is too large for the bin, Windows asks before deleting it for good. Continue?" },
                { "recycled", "Moved to the Recycle Bin: {0} items, {1}." },
                { "recycle_failed", "Could not move {0} items:" },
                { "a_keep_why", "Kept." },
            });
        }

        // ---------------------------------------------------------------
        //  Windowless mode (shared/Report.cs). Reads only; clearing exists only in the window.
        //    RepoSweep.exe --report <folder> [<folder>...] [--efu <list.efu>] [--no-efu] [--out <file>]
        // ---------------------------------------------------------------
        static void RunReport(string[] args)
        {
            AddStrings();
            var roots = new List<string>();
            foreach (var a in Report.Operands(args))
            {
                try { string f = Path.GetFullPath(a); if (Directory.Exists(f)) roots.Add(f); } catch { }
            }
            string efu = Report.Option(args, "--efu") ?? FindEfu();
            if (Array.IndexOf(args, "--no-efu") >= 0) efu = null;
            object data;
            if (roots.Count == 0)
                data = new Dictionary<string, object> { { "error", "No folder given. Usage: RepoSweep.exe --report <folder> [<folder>...] [--efu <list.efu>] [--out <file>]" } };
            else
            {
                try { data = ToReport(new Scanner().Run(roots, efu), roots); }
                catch (Exception ex) { data = new Dictionary<string, object> { { "error", ex.Message } }; }
            }
            Report.Write("RepoSweep", data, Report.OutPath(args, "RepoSweep"));
        }

        static Dictionary<string, object> ToReport(ScanResult r, IEnumerable<string> roots)
        {
            var units = new List<object>();
            foreach (var u in r.Units.OrderByDescending(x => x.Size))
            {
                var d = new Dictionary<string, object>
                {
                    { "path", u.Path }, { "name", u.Name }, { "kind", u.Kind },
                    { "size", u.Size }, { "content", u.Content }, { "rebuildable", u.Regen }, { "files", u.Files },
                    { "lastActivity", u.LastActivity }, { "group", u.Group }, { "keeper", u.Keeper },
                    { "contained", u.Contained }, { "action", u.Action }, { "note", u.Note }
                };
                if (u.Git != null)
                    d["git"] = new Dictionary<string, object>
                    {
                        { "branch", u.Git.Branch }, { "remotes", u.Git.Remotes }, { "dirty", u.Git.Dirty },
                        { "unpushed", u.Git.Unpushed }, { "stashes", u.Git.Stashes },
                        { "lastCommit", u.Git.LastCommit }, { "noCommits", u.Git.NoCommits }, { "readable", u.Git.Readable }
                    };
                units.Add(d);
            }
            var groups = new List<object>();
            foreach (var g in r.Groups.OrderByDescending(x => x.Size))
                groups.Add(new Dictionary<string, object>
                {
                    { "id", g.Id }, { "size", g.Size }, { "keeper", g.Keeper != null ? g.Keeper.Path : null },
                    { "reasons", g.Reasons.ToList() }, { "members", g.Units.Select(x => x.Path).ToList() }
                });
            Func<List<Item>, List<object>> items = list => list.OrderByDescending(x => x.Size).Take(500)
                .Select(x => (object)new Dictionary<string, object> { { "path", x.Path }, { "kind", x.Kind }, { "size", x.Size }, { "modified", x.Mtime } })
                .ToList();
            return new Dictionary<string, object>
            {
                { "roots", roots.ToList() }, { "source", r.Source }, { "notice", r.Notice == null ? null : Loc.S(r.Notice) },
                { "seconds", Math.Round(r.Took.TotalSeconds, 1) }, { "filesSeen", r.FilesSeen }, { "scannedBytes", r.Scanned },
                { "rebuildableBytes", r.RegenBytes }, { "deleteBytes", r.DeleteBytes }, { "archiveBytes", r.ArchiveBytes },
                { "pushFirst", r.PushCount },
                { "actions", "keep | delete = safe to clear | push = push first | archive" },
                { "groups", groups }, { "units", units },
                { "rebuildable", items(r.Regen) }, { "big", items(r.Big) }, { "errors", r.Errors }
            };
        }

        [STAThread]
        static void Main(string[] args)
        {
            // Lets System.IO read paths longer than 260 characters (deep worktrees). Must run first.
            try
            {
                AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
                AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
            }
            catch { }
            if (Report.Requested(args)) { Loc.LoadPack(); RunReport(args); return; }
            Dpi.Init();
            Loc.LoadPack();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainWindow());
        }
    }
}
