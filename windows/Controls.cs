using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

public static partial class Desktop
{
    [StructLayout(LayoutKind.Sequential)]
    struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct Mouse { public int X, Y, Data, Flags, Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)]
    struct Key { public ushort Vk, Scan; public int Flags, Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Explicit)]
    struct Payload { [FieldOffset(0)] public Mouse Mouse; [FieldOffset(0)] public Key Key; }
    [StructLayout(LayoutKind.Sequential)]
    struct Input { public int Type; public Payload Data; }
    delegate bool EnumProc(IntPtr h, IntPtr p);

    [DllImport("user32")] static extern bool EnumWindows(EnumProc callback, IntPtr p);
    [DllImport("user32")] static extern bool EnumChildWindows(IntPtr parent, EnumProc callback, IntPtr p);

    public static bool IsCalculator(long hwnd)
    {
        string app=Path.GetFileName(AppPath(hwnd));
        if(String.Equals(app,"CalculatorApp.exe",StringComparison.OrdinalIgnoreCase)) return true;
        if(!String.Equals(app,"ApplicationFrameHost.exe",StringComparison.OrdinalIgnoreCase)) return false;
        bool found=false;
        EnumChildWindows(new IntPtr(hwnd),(child, unused)=> {
            int pid;
            if(GetWindowThreadProcessId(child,out pid)==0) return true;
            try {
                using(var process=Process.GetProcessById(pid))
                    found=String.Equals(process.ProcessName,"CalculatorApp",StringComparison.OrdinalIgnoreCase);
            } catch(ArgumentException) { return true; }
              catch(System.ComponentModel.Win32Exception) { return true; }
            return !found;
        },IntPtr.Zero);
        return found;
    }
    [DllImport("user32", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder title, int size);
    [DllImport("user32")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32")] static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr h, out Rect r);
    [DllImport("user32")] static extern bool PrintWindow(IntPtr h, IntPtr dc, int flags);
    [DllImport("user32")] static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32")] static extern IntPtr GetAncestor(IntPtr h, int flag);
    [DllImport("user32")] static extern IntPtr WindowFromPoint(Point pt);
    [DllImport("user32")] static extern int GetSystemMetrics(int id);
    [DllImport("user32")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32")] static extern uint SendInput(uint n, Input[] events, int size);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr h, int attribute, out int value, int size);

    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr h, int attribute, out Rect value, int size);

    sealed class Pixels : IDisposable
    {
        readonly IntPtr previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
        public Pixels() { Require(previous != IntPtr.Zero, "Per-monitor DPI awareness unavailable."); }
        public void Dispose() { SetThreadDpiAwarenessContext(previous); }
    }

    class Target
    {
        public int Pid, Thread;
        public long Started;
        public Rect Frame;
        public bool Captured;
        public long Stamp;
    }
    static readonly object Sync = new object();
    static readonly Dictionary<long, Target> Targets = new Dictionary<long, Target>();
    static readonly int Self = Process.GetCurrentProcess().Id;

    static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    static Target Identify(IntPtr h)
    {
        int pid, cloak;
        int thread = GetWindowThreadProcessId(h, out pid);
        if (thread == 0 || pid == Self || !IsWindowVisible(h) || !IsWindowEnabled(h) || IsShellSurface(h) ||
            IsIconic(h) || GetAncestor(h, 2) != h ||
            DwmGetWindowAttribute(h, 14, out cloak, 4) != 0 || cloak != 0) return null;
        try
        {
            using (var process = Process.GetProcessById(pid))
                return new Target { Pid=pid, Thread=thread, Started=process.StartTime.ToFileTimeUtc() };
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    static bool Same(Target a, Target b)
    {
        return a != null && b != null && a.Pid == b.Pid && a.Thread == b.Thread && a.Started == b.Started;
    }

    /// Enumerates eligible top-level windows. Refresh retains frame state only for the same owner.
    public static Dictionary<long,string> Windows()
    {
        var list = new Dictionary<long,string>();
        var found = new Dictionary<long,Target>();
        bool ok = EnumWindows(delegate(IntPtr h, IntPtr ignored) {
            try
            {
                Target t = Identify(h);
                if (t == null) return true;
                var title = new StringBuilder(512);
                if (GetWindowText(h, title, title.Capacity) > 0)
                {
                    list[h.ToInt64()] = title.ToString();
                    found[h.ToInt64()] = t;
                }
            }
            catch (System.ComponentModel.Win32Exception) { } // Protected process.
            catch (ArgumentException) { } // Exited during enumeration.
            catch (InvalidOperationException) { }
            return true;
        }, IntPtr.Zero);
        Require(ok, "Could not enumerate windows.");
        lock (Sync)
        {
            foreach (var old in new List<long>(Targets.Keys))
                if (!found.ContainsKey(old)) Targets.Remove(old);
            foreach (var item in found)
            {
                Target prior;
                if (!Targets.TryGetValue(item.Key, out prior) || !Same(prior, item.Value))
                    Targets[item.Key] = item.Value;
            }
        }
        return list;
    }

    static Target Owner(IntPtr h)
    {
        Target t;
        Target current = Identify(h);
        lock (Sync)
            Require(Targets.TryGetValue(h.ToInt64(), out t) && Same(t, current),
                "The target changed, closed or is unavailable. Select it again.");
        return t;
    }

    // Every capture, inspection, watch poll, and input dispatch resolves the
    // owner again. A queued task cannot outlive a change to the privacy list.
    static Target Lookup(IntPtr h)
    {
        Target target=Owner(h);
        string app=Path.GetFileName(ProcessPath(target,true));
        Require(!Blocked(app),"This app is on your Never share list. Review it in Settings.");
        return target;
    }

    /// Compare by reference before and after refreshing the list to detect a reused handle.
    public static object Identity(long hwnd)
    {
        return Lookup(new IntPtr(hwnd));
    }

    static Rect Bounds(IntPtr h)
    {
        Rect r;
        Require(GetWindowRect(h, out r) && r.Right > r.Left && r.Bottom > r.Top &&
            r.Right - r.Left <= 16384 && r.Bottom - r.Top <= 16384 &&
            (long)(r.Right - r.Left) * (r.Bottom - r.Top) <= 40000000,
            "Window dimensions are unavailable or too large.");
        return r;
    }

    static void Check(IntPtr h, Target t, Rect frame)
    {
        Require(Lookup(h) == t && Bounds(h).Equals(frame), "Target moved or changed. Capture again.");
    }

    // PrintWindow paints the full GetWindowRect, including invisible resize margins.
    // Keep that coordinate origin but never dispatch into a DWM-only margin.
    static bool InVisibleFrame(IntPtr h, Point p)
    {
        Rect visible;
        return DwmGetWindowAttribute(h, 9, out visible, Marshal.SizeOf(typeof(Rect))) == 0 &&
            p.X >= visible.Left && p.X < visible.Right && p.Y >= visible.Top && p.Y < visible.Bottom;
    }

    static bool Print(IntPtr h, Bitmap bitmap, int flags)
    {
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.Black);
            var dc = g.GetHdc();
            try { if (!PrintWindow(h, dc, flags)) return false; }
            finally { g.ReleaseHdc(dc); }
        }
        // A solid canvas can be valid. A wholly black frame is ambiguous.
        for (int y=0; y<bitmap.Height; y+=Math.Max(1,bitmap.Height/64))
            for (int x=0; x<bitmap.Width; x+=Math.Max(1,bitmap.Width/64))
                if (bitmap.GetPixel(x,y).ToArgb() != Color.Black.ToArgb()) return true;
        return false;
    }

    /// Returns only the selected window as base64 JPEG, never the desktop behind it.
    public static string Capture(long hwnd)
    {
        using (new Pixels())
        {
            var h = new IntPtr(hwnd);
            Target t = Lookup(h);
            lock (Sync) t.Captured = false;
            Rect r = Bounds(h);
            using (var bmp = new Bitmap(r.Right-r.Left, r.Bottom-r.Top, PixelFormat.Format24bppRgb))
            using (var stream = new MemoryStream())
            {
                Require(Print(h,bmp,2) || Print(h,bmp,0),
                    "Window capture was refused or returned a black frame. Try a different window.");
                bmp.Save(stream, ImageFormat.Jpeg);
                Check(h, t, r);
                lock (Sync)
                {
                    t.Frame = r;
                    t.Stamp = Stopwatch.GetTimestamp();
                    t.Captured = true;
                }
                return Convert.ToBase64String(stream.ToArray());
            }
        }
    }

    // A cursor blink or clock elsewhere may change the JPEG. Keep an exact
    // 129px square at the approved point, and allow very little global drift.
    public static bool Matches(string before, string after, int x, int y, bool hasPoint)
    {
        if (String.IsNullOrEmpty(before) || String.IsNullOrEmpty(after)) return false;
        if (before == after) return true;
        if (!hasPoint) return false;
        using (var a = new MemoryStream(Convert.FromBase64String(before)))
        using (var b = new MemoryStream(Convert.FromBase64String(after)))
        using (var first = new Bitmap(a))
        using (var last = new Bitmap(b))
        {
            int w = first.Width, h = first.Height;
            if (first.Size != last.Size || x<0 || x>=w || y<0 || y>=h) return false;
            var area = new Rectangle(0,0,w,h);
            var left = first.LockBits(area,ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
            var right = last.LockBits(area,ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
            try
            {
                var rowA = new byte[3*w];
                var rowB = new byte[3*w];
                int changed = 0;
                long total = 0;
                for (int j=0; j<h; ++j)
                {
                    Marshal.Copy(IntPtr.Add(left.Scan0,j*left.Stride),rowA,0,rowA.Length);
                    Marshal.Copy(IntPtr.Add(right.Scan0,j*right.Stride),rowB,0,rowB.Length);
                    for (int i=0; i<rowA.Length; i+=3)
                    {
                        int delta = Math.Abs(rowA[i]-rowB[i]) + Math.Abs(rowA[i+1]-rowB[i+1]) +
                            Math.Abs(rowA[i+2]-rowB[i+2]);
                        if (delta == 0) continue;
                        if (Math.Abs(i/3-x)<=64 && Math.Abs(j-y)<=64) return false;
                        total += delta;
                        if (total > 3L*w*h/10 || (delta>24 && ++changed>Math.Min(1024,w*h/500))) return false;
                    }
                }
                return true;
            }
            finally { first.UnlockBits(left); last.UnlockBits(right); }
        }
    }

    static Rect Current(IntPtr h, Target t, bool consume, bool checkAge=true)
    {
        Rect r;
        lock (Sync)
        {
            Require(t.Captured && (!checkAge || Stopwatch.GetTimestamp()-t.Stamp < 120L*Stopwatch.Frequency),
                "Capture the selected window again before acting.");
            if (consume) t.Captured = false;
            r = t.Frame;
        }
        Check(h,t,r);
        return r;
    }

    /// Rejects expired, consumed, moved or unavailable windows.
    public static void Validate(long hwnd, bool checkAge=true)
    {
        using (new Pixels())
        {
            var h = new IntPtr(hwnd);
            Current(h, Lookup(h), false, checkAge);
        }
    }

    // Walk only the chosen subtree. FromPoint would instead return an overlapping application.
    static AutomationElement Walk(AutomationElement parent, System.Windows.Point point,
        int depth, ref int budget, bool editOnly = false)
    {
        if (editOnly) Require(depth < 32 && budget > 0, "Cannot resolve a unique edit field.");
        if (depth >= 32 || budget <= 0) return null;
        AutomationElement edit = null;
        bool hit = false;
        var walker = TreeWalker.ControlViewWalker;
        for (var e=walker.GetFirstChild(parent); e != null && budget > 0; e=walker.GetNextSibling(e))
        {
            --budget;
            var info = e.Current;
            if (info.IsOffscreen) continue;
            var box = info.BoundingRectangle;
            if (!box.Contains(point)) continue;
            Require(!info.IsPassword,"Password controls are excluded.");
            if (editOnly)
            {
                // A second overlapping branch makes the intended field ambiguous.
                Require(!hit && info.IsEnabled, "Overlapping or disabled controls at this point.");
                hit = true;
            }
            var child = Walk(e, point, depth+1, ref budget, editOnly);
            if (editOnly)
            {
                if (info.ControlType == ControlType.Edit)
                {
                    Require(child == null, "More than one edit field at this point.");
                    edit = e;
                }
                else edit = child;
            }
            else return child ?? e;
        }
        return edit;
    }

    /// Reports bounded accessibility labels and center coordinates, never UIA field values.
    public static string Inspect(long hwnd, bool localTour=false, bool numberedButtonsOnly=false, bool namedButtonsOnly=false)
    {
        using (new Pixels())
        {
            var h = new IntPtr(hwnd);
            var t = Lookup(h);
            Rect r = localTour ? Bounds(h) : Current(h,t,false);
            var names = new StringBuilder();
            var other = new StringBuilder();
            var queue = new Queue<AutomationElement>();
            var walker = TreeWalker.ControlViewWalker;
            queue.Enqueue(AutomationElement.FromHandle(h));
            // A deep toolbar must not consume the entire budget before reaching document controls.
            int budget = 640;
            while (budget>0 && queue.Count>0)
            {
                var parent = queue.Dequeue();
                for (var e=walker.GetFirstChild(parent); e!=null && budget>0; e=walker.GetNextSibling(e))
                {
                    --budget;
                    var info = e.Current;
                    if (info.IsOffscreen || info.IsPassword) continue;
                    var kind = info.ControlType;
                    // UIA providers can expose edit contents as Name or on descendants.
                    bool edit = kind == ControlType.Edit;
                    if (!edit) queue.Enqueue(e);
                    if (kind == ControlType.Document || kind == ControlType.Text || !info.IsEnabled) continue;
                    if ((localTour || numberedButtonsOnly || namedButtonsOnly) && kind != ControlType.Button) continue;
                    var box = info.BoundingRectangle;
                    if (box.IsEmpty || box.Width<=0 || box.Height<=0) continue;
                    string label = edit ? "text field" : info.Name;
                    if (String.IsNullOrWhiteSpace(label)) continue;
                    if (numberedButtonsOnly && (label.Length!=1 || label[0]<'0' || label[0]>'9')) continue;
                    if (namedButtonsOnly && (label.Length>120 || label.IndexOfAny(new[]{'\r','\n','\t'})>=0)) continue;
                    if (namedButtonsOnly) label=label.Trim();
                    label = label.Replace('\r',' ').Replace('\n',' ').Replace('\t',' ');
                    bool interactive = edit || kind == ControlType.Button || kind == ControlType.CheckBox ||
                        kind == ControlType.ComboBox || kind == ControlType.TabItem || kind == ControlType.MenuItem ||
                        kind == ControlType.Hyperlink || kind == ControlType.RadioButton || kind == ControlType.TreeItem;
                    (interactive ? names : other).AppendFormat(System.Globalization.CultureInfo.InvariantCulture,
                        "{0} ({1:0},{2:0}) {3}\n", edit ? "edit" : info.LocalizedControlType,
                        box.X+box.Width/2-r.Left, box.Y+box.Height/2-r.Top, label.Substring(0,Math.Min(120,label.Length)));
                }
            }
            Check(h,t,r);
            return names.Append(other).ToString();
        }
    }

    // Resolve only explicit, single-button requests. Never infer a click from
    // instructions in the window, or choose between two controls with the same label.
    public static int[] NamedButton(long hwnd, string name, System.Threading.CancellationToken token = default(System.Threading.CancellationToken))
    {
        using (new Pixels())
        {
            var h=new IntPtr(hwnd);
            var target=Lookup(h);
            var r=Current(h,target,false);
            var queue=new Queue<AutomationElement>();
            var walker=TreeWalker.ControlViewWalker;
            queue.Enqueue(AutomationElement.FromHandle(h));
            int budget=640;
            int[] found=null;
            bool truncated=false;
            while(queue.Count>0)
            {
                if(budget<=0) { truncated=true; break; }
                token.ThrowIfCancellationRequested();
                var parent=queue.Dequeue();
                for(var e=walker.GetFirstChild(parent); e!=null; e=walker.GetNextSibling(e))
                {
                    if(budget<=0) { truncated=true; break; }
                    token.ThrowIfCancellationRequested();
                    --budget;
                    var info=e.Current;
                    if(info.IsOffscreen || info.IsPassword) continue;
                    var kind=info.ControlType;
                    if(kind!=ControlType.Edit) queue.Enqueue(e);
                    if(kind!=ControlType.Button) continue;
                    if(!String.Equals((info.Name ?? "").Trim(),name,StringComparison.OrdinalIgnoreCase)) continue;
                    Require(found==null,"Multiple buttons have that name. Specify the surrounding controls.");
                    Require(info.IsEnabled,"The requested button is disabled.");
                    var box=info.BoundingRectangle;
                    Require(!box.IsEmpty && box.Width>0 && box.Height>0,"Button has no visible bounds.");
                    int x=(int)Math.Floor(box.X+box.Width/2), y=(int)Math.Floor(box.Y+box.Height/2);
                    Require(x>=r.Left && y>=r.Top && x<r.Right && y<r.Bottom,"Button outside target window.");
                    found=new[]{x-r.Left,y-r.Top};
                }
                if(truncated) break;
            }
            Check(h,target,r);
            return truncated ? null : found;
        }
    }

    static AutomationElement Focus(AutomationElement root)
    {
        var focused = AutomationElement.FocusedElement;
        for (var e=focused; e != null; e=TreeWalker.RawViewWalker.GetParent(e))
        {
            Require(!e.Current.IsPassword, "Password fields are excluded.");
            if (Automation.Compare(e,root)) return focused;
        }
        throw new InvalidOperationException("Focus a control in the selected window first.");
    }

    static void ValidateAction(AutomationElement e, AutomationElement root, System.Windows.Point point)
    {
        var ancestor = e;
        int remaining = 32;
        while (ancestor != null && remaining-- > 0 && !Automation.Compare(ancestor,root))
        {
            Require(!ancestor.Current.IsPassword,"Password controls are excluded.");
            ancestor = TreeWalker.ControlViewWalker.GetParent(ancestor);
        }
        Require(ancestor != null && Automation.Compare(ancestor,root), "Control left the selected window.");
        var current = e.Current;
        Require(current.IsEnabled && !current.IsPassword && !current.IsOffscreen &&
            current.BoundingRectangle.Contains(point), "Control changed before action.");
    }

    static string Background(IntPtr h, Target t, Rect r, string op, Point p, string text, int amount, System.Threading.CancellationToken token, bool hadFocus)
    {
        var root = AutomationElement.FromHandle(h);
        var walker = TreeWalker.ControlViewWalker;
        int budget = 640;
        var point = new System.Windows.Point(p.X,p.Y);
        var e = Walk(root, point, 0, ref budget, op == "type");
        Require(e != null && budget > 0, "Could not locate a safe control at this point.");
        for (; e != null; e=walker.GetParent(e))
        {
            bool atRoot = Automation.Compare(e, root);
            bool scrolling = op=="scroll" || op=="hscroll";
            if (atRoot && !scrolling) break;
            Require(e.Current.IsEnabled && !e.Current.IsPassword, "Control disabled or protected.");
            object action;
            bool disclosure = op=="expand" || op=="collapse";
            if (op=="click" || disclosure)
            {
                var kind = e.Current.ControlType;
                // A selectable item may also offer Invoke, which can open it instead of selecting it.
                var pattern = InvokePattern.Pattern;
                if (disclosure)
                {
                    if (kind != ControlType.ComboBox && kind != ControlType.TreeItem &&
                        kind != ControlType.MenuItem) continue;
                    pattern = ExpandCollapsePattern.Pattern;
                }
                else if (kind == ControlType.CheckBox || (kind == ControlType.Button &&
                    e.TryGetCurrentPattern(TogglePattern.Pattern, out action)))
                    pattern = TogglePattern.Pattern;
                else if (kind == ControlType.RadioButton || kind == ControlType.TabItem ||
                    kind == ControlType.ListItem || kind == ControlType.TreeItem || kind == ControlType.DataItem)
                    pattern = SelectionItemPattern.Pattern;

                if (e.TryGetCurrentPattern(pattern, out action))
                {
                    ValidateAction(e,root,point);
                    Require(e.Current.ControlType == kind, "Control type changed before action.");
                    Check(h,t,r);
                    token.ThrowIfCancellationRequested();
                    if (pattern == ExpandCollapsePattern.Pattern)
                    {
                        var element = (ExpandCollapsePattern)action;
                        var state = element.Current.ExpandCollapseState;
                        Require(state != ExpandCollapseState.LeafNode, "This control cannot expand.");
                        if (op=="expand" && state!=ExpandCollapseState.Expanded) element.Expand();
                        if (op=="collapse" && state!=ExpandCollapseState.Collapsed) element.Collapse();
                        return "Requested " + op + ".";
                    }
                    if (pattern == TogglePattern.Pattern)
                    {
                        ((TogglePattern)action).Toggle();
                        return "Requested toggle.";
                    }
                    if (pattern == SelectionItemPattern.Pattern)
                    {
                        ((SelectionItemPattern)action).Select();
                        return "Requested selection.";
                    }
                    ((InvokePattern)action).Invoke();
                    return "Invoked control.";
                }
                Require(pattern == InvokePattern.Pattern, "This control does not support the requested background action.");
            }
            if (scrolling && e.TryGetCurrentPattern(ScrollPattern.Pattern, out action))
            {
                var scroll = (ScrollPattern)action;
                bool horizontal = op=="hscroll";
                if (!(horizontal ? scroll.Current.HorizontallyScrollable : scroll.Current.VerticallyScrollable))
                {
                    if (atRoot) break;
                    continue;
                }
                var step = (amount>0)==horizontal ? ScrollAmount.SmallIncrement : ScrollAmount.SmallDecrement;
                bool initiallyFocused=GetForegroundWindow()==h;
                for (int i=0;i<Math.Abs(amount);++i)
                {
                    ValidateAction(e,root,point);
                    Check(h,t,r);
                    token.ThrowIfCancellationRequested();
                    if(i>0 && !initiallyFocused && GetForegroundWindow()==h)
                        throw new DispatchedException("Scrolling stopped because the target took focus.");
                    scroll.Scroll(horizontal ? step : ScrollAmount.NoAmount, horizontal ? ScrollAmount.NoAmount : step);
                }
                return horizontal ? "Requested horizontal scroll." : "Requested vertical scroll.";
            }
            if (op == "type")
            {
                Require(e.TryGetCurrentPattern(ValuePattern.Pattern, out action), "No writable field at this point.");
                var value = (ValuePattern)action;
                ValidateAction(e,root,point);
                Require(e.Current.ControlType == ControlType.Edit && !value.Current.IsReadOnly,
                    "The selected edit field changed or is not writable.");
                Check(h,t,r);
                token.ThrowIfCancellationRequested();
                // Some providers publish the value asynchronously. Only retry the
                // read, never the write. An uncertain result still stops the task.
                value.SetValue(text);
                var wait=Stopwatch.StartNew();
                try {
                    while(!token.IsCancellationRequested) {
                        if(!hadFocus && GetForegroundWindow()==h)
                            throw new DispatchedException("Field replacement sent. The target took focus, so the task stopped.");
                        Check(h,t,r);
                        ValidateAction(e,root,point);
                        if(e.Current.ControlType!=ControlType.Edit) break;
                        if(value.Current.Value==text) return "Verified field contents.";
                        int remaining=150-(int)wait.ElapsedMilliseconds;
                        if(remaining<=0 || token.WaitHandle.WaitOne(Math.Min(25,remaining))) break;
                    }
                }
                catch (DispatchedException) {throw;}
                catch (ElementNotAvailableException) {}
                catch (InvalidOperationException) {}
                catch (COMException) {}
                catch (UnauthorizedAccessException) {}
                throw new DispatchedException("Field replacement sent but not verified. Check the field before continuing.");
            }
            if (atRoot) break;
        }
        throw new InvalidOperationException("No compatible background action. Drive mode requires explicit approval.");
    }

    static readonly Dictionary<string,ushort> Keys = new Dictionary<string,ushort>(StringComparer.OrdinalIgnoreCase) {
        {"tab",9},{"enter",13},{"return",13},{"escape",27},{"esc",27},{"space",32},
        {"pageup",33},{"pagedown",34},{"end",35},{"home",36},{"left",37},{"up",38},{"right",39},{"down",40},
        {"backspace",8},{"delete",46}
    };

    static Input Keyboard(ushort vk, ushort scan, int flags)
    {
        return new Input { Type=1, Data=new Payload { Key=new Key { Vk=vk, Scan=scan, Flags=flags } } };
    }

    // Keep shortcuts limited to selection and navigation. Send modifier-up in the
    // same batch so cancellation cannot split an approved chord.
    static Input[] KeyStroke(string text)
    {
        string[] parts = (text ?? "").ToLowerInvariant().Split('+');
        ushort key, modifier = 0;
        if (parts.Length == 2)
        {
            if (parts[0] == "ctrl" || parts[0] == "control") modifier = 17;
            else if (parts[0] == "shift") modifier = 16;
            Require(modifier != 0, "Unsupported modifier.");
        }
        Require(parts.Length <= 2, "Only one modifier is supported.");
        string name = parts[parts.Length - 1];
        if (modifier == 17 && name == "a") key = 65;
        else
        {
            Require(Keys.TryGetValue(name,out key), "Unsupported key.");
            Require(modifier == 0 || (modifier == 16 && name == "tab") || name == "left" || name == "right" || name == "home" || name == "end",
                "Unsupported shortcut.");
        }
        int flags = key>=33 && key<=46 ? 1 : 0;
        var down = Keyboard(key,0,flags);
        var up = Keyboard(key,0,flags|2);
        return modifier == 0 ? new [] { down, up }
                             : new [] { Keyboard(modifier,0,0), down, up, Keyboard(modifier,0,2) };
    }

    static Input Pointer(int flags, int x, int y, int data)
    {
        return new Input { Data=new Payload { Mouse=new Mouse { Flags=flags, X=x, Y=y, Data=data } } };
    }

    static void Send(IntPtr h, Target t, Rect r, System.Threading.CancellationToken token, Input[] events)
    {
        Check(h,t,r);
        foreach (int vk in new int[] {1,2,4,13,16,17,18,0x59,91,92})
            Require(GetAsyncKeyState(vk)>=0, "Release modifiers, approval keys and mouse buttons before Drive.");
        Require(GetForegroundWindow()==h, "The selected window lost focus.");
        token.ThrowIfCancellationRequested();
        uint accepted=SendInput((uint)events.Length,events,Marshal.SizeOf(typeof(Input)));
        Require(accepted>0,"Windows rejected the input. Check the target.");
        if(accepted!=events.Length)
            throw new DispatchedException("Windows accepted partial input. Check the target before continuing.");
    }

    public sealed class DispatchedException : InvalidOperationException
    {
        public DispatchedException(string message) : base(message) {}
    }

    // SendInput counts accepted records, not characters received by an editor.
    // Pace complete Unicode scalars and stop on a changed edit rather than retrying.
    static void TypeAtCaret(IntPtr h, Target t, Rect r, AutomationElement root, AutomationElement focus,
        string text, System.Threading.CancellationToken token)
    {
        var kind=focus.Current.ControlType;
        Require(kind==ControlType.Edit || kind==ControlType.Document,"Focus an editable text field first.");
        int sent=0;
        try {
            while(sent<text.Length) {
                token.ThrowIfCancellationRequested();
                Require(Automation.Compare(Focus(root),focus) && focus.Current.HasKeyboardFocus &&
                    focus.Current.IsEnabled && focus.Current.ControlType==kind,"The focused field changed.");
                char first=text[sent];
                bool pair=Char.IsHighSurrogate(first);
                var events=new Input[pair?4:2];
                events[0]=Keyboard(0,first,4);
                events[1]=Keyboard(0,first,6);
                if(pair) {
                    events[2]=Keyboard(0,text[sent+1],4);
                    events[3]=Keyboard(0,text[sent+1],6);
                }
                Send(h,t,r,token,events);
                sent+=pair?2:1;
                if(sent<text.Length) token.WaitHandle.WaitOne(10);
            }
        }
        catch (DispatchedException) {throw;}
        catch (Exception) {
            if(sent==0) throw;
            throw new DispatchedException("Typing stopped after partial input. Check the field before continuing.");
        }
    }

    static void CheckPointer(IntPtr h, Point point)
    {
        Point cursor;
        Require(GetCursorPos(out cursor) && Math.Abs(cursor.X-point.X)<=1 && Math.Abs(cursor.Y-point.Y)<=1 &&
            InVisibleFrame(h,cursor) && GetAncestor(WindowFromPoint(cursor),2)==h && WindowFromPoint(cursor)==WindowFromPoint(point),
            "The pointer moved or another window covered this point.");
    }

    static Input Move(IntPtr h, Point point)
    {
        int dx=point.X-GetSystemMetrics(76), dy=point.Y-GetSystemMetrics(77);
        int w=GetSystemMetrics(78), ht=GetSystemMetrics(79);
        Require(dx>=0 && dx<w && dy>=0 && dy<ht && GetAncestor(WindowFromPoint(point),2)==h,
            "The point is off screen or covered by another window.");
        return Pointer(0xC001,(int)((dx+0.5)*65536/w),(int)((dy+0.5)*65536/ht),0);
    }

    // Preflight every point on the approved straight line. Send the drag in one
    // batch so a cancellation cannot leave the button down between events.
    static Input[] Drag(IntPtr h, Point start, Point end, System.Threading.CancellationToken token)
    {
        int dx=end.X-start.X, dy=end.Y-start.Y;
        int steps=Math.Max(Math.Abs(dx),Math.Abs(dy));
        Require(steps>0 && steps<=2048 && InVisibleFrame(h,end), "Drag outside visible frame or too long.");
        var events=new Input[steps+2];
        events[0]=Pointer(2,0,0,0);
        for(int i=1;i<=steps;++i)
        {
            token.ThrowIfCancellationRequested();
            var point=new Point(start.X+(int)Math.Round(dx*(double)i/steps),start.Y+(int)Math.Round(dy*(double)i/steps));
            events[i]=Move(h,point);
        }
        events[steps+1]=Pointer(4,0,0,0);
        return events;
    }

    /// Consumes one captured frame per approved action. Coordinates are physical window pixels.
    /// Background type replaces only the unique writable edit at the approved point. Drive type inserts Unicode at the caret.
    public static string Execute(long hwnd, string mode, string op, int x, int y, string text, int amount, System.Threading.CancellationToken token, int endX=-1, int endY=-1)
    {
        using (new Pixels())
        {
            Require(mode=="Background" || mode=="Drive", "Live control is disabled.");
            bool scrolling = op=="scroll" || op=="hscroll";
            bool pointer = scrolling || op=="click" ||
                (mode=="Drive" && (op=="move" || op=="right" || op=="double" || op=="drag")) ||
                (mode=="Background" && (op=="expand" || op=="collapse"));
            Require(pointer || op=="type" || op=="key", "Unsupported operation.");
            if (scrolling) Require(amount!=0 && amount>=-20 && amount<=20, "Invalid scroll amount.");
            if (op=="type")
            {
                Require(!String.IsNullOrEmpty(text) && text.Length<=2000, "Invalid text length.");
                for(int i=0;i<text.Length;++i) {
                    Require(!Char.IsControl(text[i]),"Send control keys separately.");
                    if(Char.IsSurrogate(text[i])) {
                        Require(Char.IsSurrogatePair(text,i),"Invalid Unicode text.");
                        ++i;
                    }
                }
            }
            if (op=="key") Require(mode=="Drive", "Keys require Drive mode.");
            var stroke = op=="key" ? KeyStroke(text) : null;
            var h = new IntPtr(hwnd);
            Target t = Lookup(h);
            Rect r = Current(h,t,true);
            if (op=="drag") Require(endX>=0 && endY>=0 && endX<r.Right-r.Left && endY<r.Bottom-r.Top,
                "Drag endpoint outside selected window.");
            var p = new Point(r.Left+x, r.Top+y);
            if (pointer || mode=="Background")
                Require(x>=0 && y>=0 && x<r.Right-r.Left && y<r.Bottom-r.Top && InVisibleFrame(h,p),
                    "Point outside visible window.");
            if (mode=="Background") {
                bool hadFocus=GetForegroundWindow()==h;
                var result=Background(h,t,r,op,p,text,amount,token,hadFocus);
                if(!hadFocus) {
                    // UI Automation providers can activate the app asynchronously.
                    for(int i=0;i<9;++i) {
                        if(GetForegroundWindow()==h)
                            throw new DispatchedException("Background action sent. The target took focus, so the task stopped.");
                        if(token.WaitHandle.WaitOne(25)) break;
                    }
                }
                return result;
            }

            token.ThrowIfCancellationRequested();
            if (GetForegroundWindow()!=h)
            {
                Require(SetForegroundWindow(h), "Bring the selected window to the front.");
                var wait=Stopwatch.StartNew();
                while (GetForegroundWindow()!=h && wait.ElapsedMilliseconds<500)
                {
                    token.ThrowIfCancellationRequested();
                    System.Threading.Thread.Sleep(25);
                }
                Require(GetForegroundWindow()==h, "Bring the selected window to the front.");
            }
            if (pointer)
            {
                Send(h,t,r,token,new [] {Move(h,p)});
                CheckPointer(h,p);
                if (op=="move") return "Moved pointer to selected window.";
                Input[] events;
                if (op=="drag") events=Drag(h,p,new Point(r.Left+endX,r.Top+endY),token);
                else if (scrolling) events=new [] {Pointer(op=="hscroll" ? 0x1000 : 0x0800,0,0,amount*120)};
                else if (op=="right") events=new [] {Pointer(8,0,0,0),Pointer(16,0,0,0)};
                else if (op=="double") events=new [] {Pointer(2,0,0,0),Pointer(4,0,0,0),Pointer(2,0,0,0),Pointer(4,0,0,0)};
                else events=new [] {Pointer(2,0,0,0),Pointer(4,0,0,0)};
                CheckPointer(h,p);
                Send(h,t,r,token,events);
            }
            else
            {
                var root = AutomationElement.FromHandle(h);
                AutomationElement focus = null;
                var focusWait = Stopwatch.StartNew();
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    try { focus = Focus(root); break; }
                    catch (InvalidOperationException)
                    {
                        if (focusWait.ElapsedMilliseconds >= 500) throw;
                        System.Threading.Thread.Sleep(25);
                    }
                }
                Require(focus.Current.HasKeyboardFocus && !focus.Current.IsPassword, "Focus changed or protected.");
                if (op=="key")
                {
                    Send(h,t,r,token,stroke);
                }
                else
                {
                    TypeAtCaret(h,t,r,root,focus,text,token);
                }
            }
            return "Sent " + op + " to selected window.";
        }
    }
    [DllImport("user32")] static extern bool GetCursorPos(out Point p);
}
