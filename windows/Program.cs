using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using UniformGridAlias = System.Windows.Controls.Primitives.UniformGrid;
using Forms = System.Windows.Forms;

partial class Program
{
    [DllImport("user32",SetLastError=true)] static extern bool RegisterHotKey(IntPtr h,int id,int mods,int key);
    [DllImport("user32")] static extern bool UnregisterHotKey(IntPtr h,int id);
    readonly Window win;
    readonly Voice voice;
    readonly Forms.NotifyIcon tray = new Forms.NotifyIcon();
    readonly bool review;
    string mode, stopKey;
    bool folded, closing, hotkey, loadingReview;
    CancellationTokenSource active;
    TaskCompletionSource<bool> approval;
    TaskCompletionSource<string> choicePrompt;
    sealed class QueuedTask { public long Hwnd; public object Identity; public string Title, Mode, Request; }
    readonly List<QueuedTask> taskQueue = new List<QueuedTask>();
    T Get<T>(string name) where T:class { return (T)win.FindName(name); }
    Button Btn(string name) { return Get<Button>(name); }
    TextBox Request { get { return Get<TextBox>("Request"); } }
    ComboBox Target { get { return Get<ComboBox>("Target"); } }
    CheckBox Hands { get { return Get<CheckBox>("Hands"); } }
    void Status(string message) { Get<TextBlock>("Status").Text=JapaneseLog(message); }
    void Expand(bool open)
    {
        folded=!open;
        Get<StackPanel>("Details").Visibility=open?Visibility.Visible:Visibility.Collapsed;
        Btn("Fold").Content=open?"−":"+";
        Get<StackPanel>("Timeline").Visibility=open?Visibility.Visible:Visibility.Collapsed;
        win.Width=open?388:342;
    }
    void Refresh()
    {
        try {
            object selected=Target.SelectedValue, identity=null;
            if(selected!=null) {
                try { identity=Desktop.Identity((long)selected); }
                catch(InvalidOperationException) {}
            }
            var windows=Desktop.Windows();
            Target.ItemsSource=windows;
            Target.SelectedIndex=-1;
            if(identity!=null && windows.ContainsKey((long)selected) &&
                Object.ReferenceEquals(identity,Desktop.Identity((long)selected))) {
                Target.SelectedValue=selected;
                return;
            }
            Status(Target.Items.Count==0?"No eligible windows. Open an app and refresh.":"Choose a window to get started.");
        } catch { Status("Could not list windows. Try Refresh."); }
    }
    void Mode(string selected)
    {
        mode=selected;
        foreach(Button b in Get<UniformGridAlias>("Modes").Children) {
            bool on=b.Name==(mode=="Background"?"BackgroundMode":mode);
            b.Background=on?(Brush)win.Resources["Surface"]:Brushes.Transparent;
            b.Foreground=(Brush)win.Resources["Ink"];
            b.FontWeight=on?FontWeights.Bold:FontWeights.Normal;
        }
        Get<TextBlock>("Hint").Text=mode=="Preview"?"操作候補だけを表示します。":
            mode=="Background"?"対応するボタンや入力欄を操作します。":"マウスとキーボードを使って操作します。";
        UpdatePreviewTools();
    }
    void Notify(string title, string message, Forms.ToolTipIcon icon = Forms.ToolTipIcon.Info)
    {
        if(closing || exportOnly || String.IsNullOrWhiteSpace(message)) return;
        try {
            string body=message.Length>200?message.Substring(0,197)+"…":message;
            tray.ShowBalloonTip(4000,title,body,icon);
        } catch(Exception) {}
    }
    void Show()
    {
        win.Show(); win.WindowState=WindowState.Normal; Expand(true); win.Activate(); Fit();
    }
    void Cancel()
    {
        rememberedButton=null;
        rememberedWindow=null;
        if(loadingReview && !closing) { win.Close(); return; }
        StopNarration();
        if(closing) StopWatch("Watch stopped.");
        StopRecording();
        bool hadQueue=taskQueue.Count>0;
        taskQueue.Clear();
        RenderQueue();
        if(active!=null) active.Cancel();
        shortcutHeld=false;
        if(approval!=null) approval.TrySetResult(false);
        if(choicePrompt!=null) choicePrompt.TrySetResult(null);
        Hands.IsChecked=false;
        voice.Stop();
        Status(hadQueue?"Stopped and cleared queued tasks.":"Stopped. Already dispatched input cannot be undone.");
    }
    void AudioStatus(string message)
    {
        if(voice.Listening) Label("Listening","#F85A2A");
        else if(voice.Transcribing || message=="Finishing dictation") Label("Transcribing","#EC8D15");
        else if(active==null) Label("Ready","#28A578");
        Btn("Talk").IsEnabled=!voice.Transcribing && active==null && Hands.IsChecked!=true;
        Btn("Wave").IsEnabled=!voice.Listening && !voice.Transcribing;
        Hands.IsEnabled=!voice.Transcribing && (active==null || Hands.IsChecked==true);
        if(!voice.Listening) Hands.IsChecked=false;
        if(active==null) Status(message);
    }
    void Heard(string words)
    {
        string spoken=words.Trim().TrimEnd('.', '!', '。', '！');
        if(String.Equals(spoken,"stop",StringComparison.OrdinalIgnoreCase) || spoken=="停止" || spoken=="ストップ") { Cancel(); return; }
        if(active!=null) {
            if(Get<CheckBox>("AutoTarget").IsChecked==true) return;
            if(!review && localRequest==null && Target.SelectedValue!=null && !String.IsNullOrWhiteSpace(words)) {
                var title=((KeyValuePair<long,string>)Target.SelectedItem).Value;
                EnqueueTask((long)Target.SelectedValue,title,mode,words.Trim());
            }
            return;
        }
        Request.Text=words;
        Run();
    }
    Program(bool mcp, long initialWindow)
    {
        review=mcp;
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("Panel.xaml"))
            win=(Window)XamlReader.Load(stream);
        win.MaxHeight=SystemParameters.WorkArea.Height-16;
        voice=new Voice(Heard,AudioStatus);
        var providers=Get<ComboBox>("Provider");
        providers.ItemsSource=new[]{"Codex CLI","LMStudio","Ollama","vLLM","Local server","OpenAI","Anthropic","Gemini","OpenRouter"};
        providers.SelectionChanged+=delegate {
            Get<TextBox>("Model").Text=Preset((string)providers.SelectedItem);
        };
        providers.SelectedIndex=0;
        foreach(Button b in Get<UniformGridAlias>("Modes").Children)
            b.Click+=delegate { preferencesChanged=true; Mode(b.Name=="BackgroundMode"?"Background":b.Name); };
        Get<CheckBox>("RememberButton").Unchecked+=delegate { rememberedWindow=null; rememberedButton=null; };
        Mode("Preview");
        BindPanel();
        BindPreferences();
        BindGuide();
        BindUpdater();
        BindPreviewTools();
        BindHistory();
        BindPrivacy();
        BindProgress();
        BindReceipts();
        BindScheduler();
        Btn("ClearQueue").Click+=delegate { taskQueue.Clear(); RenderQueue(); Status("Queue cleared."); };
        Btn("SetupHelp").Visibility=review?Visibility.Collapsed:Visibility.Visible;
        BindSpeech();
        Btn("Record").Click+=delegate {if(recording==null) Dictate("record",false); else FinishSpeech();};
        Btn("Refresh").Click+=delegate { Refresh(); };
        Btn("Clear").Click+=delegate { Request.Clear(); Request.Focus(); };
        Btn("Fold").Click+=delegate { Expand(folded); };
        Btn("Run").Click+=delegate { Run(); };
        Btn("Stop").Click+=delegate { Cancel(); };
        Btn("Allow").Click+=delegate { if(approval!=null) approval.TrySetResult(true); };
        var talk=Btn("Talk");
        talk.PreviewMouseLeftButtonDown+=(s,e)=>{e.Handled=true; if(talk.CaptureMouse()) StartSpeech();};
        talk.PreviewMouseLeftButtonUp+=(s,e)=>{e.Handled=true; talk.ReleaseMouseCapture();};
        talk.LostMouseCapture+=delegate { ReleaseSpeech(); };
        talk.PreviewKeyDown+=(s,e)=>{if(e.Key==Key.Space&&!e.IsRepeat) StartSpeech();};
        talk.PreviewKeyUp+=(s,e)=>{if(e.Key==Key.Space) ReleaseSpeech();};
        talk.LostKeyboardFocus+=delegate {ReleaseSpeech();};
        Hands.Checked+=delegate { StopNarration(); voice.Start(true); talk.IsEnabled=!voice.Listening; };
        Hands.Unchecked+=delegate { voice.Stop(); talk.IsEnabled=active==null; };
        win.PreviewKeyDown+=(s,e)=>{
            if(approval!=null && Btn("Allow").IsKeyboardFocused && (e.Key==Key.Y || e.Key==Key.Enter)) {
                e.Handled=true;
                if(!e.IsRepeat && Keyboard.Modifiers==ModifierKeys.None) approval.TrySetResult(true);
                return;
            }
            if(e.Key!=Key.Escape) return;
            if(Guiding) {
                if(!ExplorerList.IsDropDownOpen) { e.Handled=true;Guide(false); }
                return;
            }
            // An idle dropdown handles Escape itself, restoring the previous selection.
            if(active==null && recording==null && !loadingReview && !voice.Listening && !voice.Transcribing &&
               (providers.IsDropDownOpen || Target.IsDropDownOpen || Get<ComboBox>("Limit").IsDropDownOpen ||
                Get<ComboBox>("Models").IsDropDownOpen || Get<ComboBox>("ProgressChoices").IsDropDownOpen || Get<ComboBox>("SpeechEngine").IsDropDownOpen || Get<ComboBox>("Device").IsDropDownOpen)) return;
            Cancel();
        };
        loadingReview=review;
        if(review) Busy(true);
        win.Loaded+=async delegate {
            if(!exportOnly) LoadPreferences();
            var h=new WindowInteropHelper(win).Handle;
            HwndSource.FromHwnd(h).AddHook(Hook);
            int error=0;
            foreach(int key in new int[]{9,10,8,7,6,5,4,3,2,1,11}) {
                if(!RegisterHotKey(h,1,0x4003,0x6F+key)) {error=Marshal.GetLastWin32Error();continue;}
                hotkey=true;
                stopKey="Ctrl+Alt+F"+key;
                Btn("Stop").ToolTip=stopKey;
                break;
            }
            Get<TextBlock>("Keys").Text=hotkey?"Stop with "+stopKey+" or press Esc twice.":"Global shortcut unavailable. Use Stop." ;
            Refresh();
            if(initialWindow!=0) {
                Target.SelectedValue=initialWindow;
                if(Target.SelectedIndex<0) Status("Requested window unavailable. Choose a visible window.");
            }
            if(!exportOnly && !review && initialWindow==0 && !File.Exists(Path.Combine(DataPath,"settings.json"))) Guide(true);
            if(!hotkey) Status("Global stop unavailable ("+error+"). Use Stop or Esc here.");
            if(review) {
                win.Title="Parachuting • Request review • "+stopKey;

                Status("Waiting for the request…");
                var read=Task.Run(()=>ReadReview());
                if(await Task.WhenAny(read,Task.Delay(TimeSpan.FromSeconds(15)))!=read || read.IsFaulted || read.Result==null) {
                    if(!closing) win.Close();
                    return;
                }
                if(closing) return;
                Request.Text=read.Result;
                loadingReview=false;
                Busy(false);
                Status("External request. Review it, select a window, then Run. Only a status is returned.");
            }
        };
        tray.Icon=System.Drawing.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location) ?? System.Drawing.SystemIcons.Application;
        tray.Text="Parachuting";
        tray.DoubleClick+=delegate { Show(); };
        tray.BalloonTipClicked+=delegate { Show(); };
        tray.ContextMenuStrip=new Forms.ContextMenuStrip();
        tray.ContextMenuStrip.Items.Add("Show Parachuting",null,delegate { Show(); });
        tray.ContextMenuStrip.Items.Add("Stop",null,delegate { Cancel(); });
        tray.ContextMenuStrip.Items.Add("Exit",null,delegate { win.Close(); });
        tray.Visible=true;
        win.StateChanged+=delegate {
            if(win.WindowState==WindowState.Minimized) {
                if(watched!=null && active==null && recording==null && !voice.Listening && !voice.Transcribing) {
                    win.Hide(); Notify("Parachuting","Watching progress until "+watchEnd.ToLocalTime().ToString("t"));
                } else if(active!=null && mode!="Drive") {
                    if(!closing) { win.Hide(); Notify("Parachuting","Working in the background. Click to reopen."); }
                } else {
                    Cancel(); if(!closing) win.Hide();
                }
            }
        };
        win.Closing+=delegate {
            closing=true; SavePreferences(); pulse.Stop(); Cancel(); voice.Dispose();
            if(shortcutRegistered) UnregisterHotKey(new WindowInteropHelper(win).Handle,2);
            if(hotkey) UnregisterHotKey(new WindowInteropHelper(win).Handle,1);
            tray.Dispose();
        };
    }
    IntPtr Hook(IntPtr h,int msg,IntPtr w,IntPtr l,ref bool handled)
    {
        if(msg==0x312 && w.ToInt32()==1) {Cancel();handled=true;}
        if(msg==0x312 && w.ToInt32()==2 && shortcutRegistered) {
            handled=true;
            if(!Guiding && recording==null && !closing && !loadingReview && active==null && !voice.Listening && !voice.Transcribing) {
                if(Target.SelectedIndex<0) {Show();Status("Choose a window before using push to talk.");}
                else { shortcutHeld=true;StartSpeech(); }
            }
        }
        return IntPtr.Zero;
    }

    public class Plan {
        public string error {get;set;}
        public string op {get;set;}
        public int x {get;set;}
        public int y {get;set;}
        public int endX {get;set;}
        public int endY {get;set;}
        public bool Point(string mode) {
            return op!="key" && op!="done" && op!="ask" && (op!="type" || mode=="Background");
        }
        public int amount {get;set;}
        public string text {get;set;}
        public string ButtonLabel {get;set;}
        public string[] choices {get;set;}
        public string DisplayJapanese() {
            string point="("+x+", "+y+")";
            switch(op) {
                case "click": return String.IsNullOrEmpty(ButtonLabel)?point+" をクリック":"「"+ButtonLabel+"」ボタンを押す";
                case "right": return point+" を右クリック";
                case "double": return point+" をダブルクリック";
                case "move": return point+" に移動";
                case "drag": return point+" から ("+endX+", "+endY+") にドラッグ";
                case "scroll": case "hscroll": return point+" でスクロール（"+amount+"）";
                case "type": return "入力："+text;
                case "key": return "キー："+text;
                case "expand": return point+" を展開";
                case "collapse": return point+" を折りたたむ";
                case "done": return text;
                default: return ToString();
            }
        }
        public override string ToString() {
            if(op=="click" && !String.IsNullOrEmpty(ButtonLabel))
                return "Click button: "+ButtonLabel;
            if(op=="drag") return "Drag from ("+x+", "+y+") to ("+endX+", "+endY+")";
            if(op=="scroll"||op=="hscroll") return op+" at ("+x+", "+y+") • wheel "+amount;
            if(op!="type" && op!="key" && op!="done") return op+" at ("+x+", "+y+")";
            return op+"  "+text;
        }
    }
    static bool SafeReviewText(string text)
    {
        if(String.IsNullOrWhiteSpace(text) || Encoding.UTF32.GetByteCount(text)>8000) return false;
        for(int i=0;i<text.Length;i++) {
            char c=text[i];
            if(c=='\r' || c=='\n' || c=='\t') continue;
            var cat=System.Globalization.CharUnicodeInfo.GetUnicodeCategory(text,i);
            if(cat==System.Globalization.UnicodeCategory.Control ||
               cat==System.Globalization.UnicodeCategory.Format ||
               cat==System.Globalization.UnicodeCategory.Surrogate) return false;
            if(Char.IsSurrogatePair(text,i)) i++;
        }
        return true;
    }
    // Console streams can block until EOF. Read on a worker and bound the UTF-8
    // payload to the MCP limit of 2,000 Unicode code points, including surrogate pairs.
    static string ReadReview()
    {
        try {
            using(var input=Console.OpenStandardInput()) {
                var bytes=new byte[8001];
                int total=0;
                while(total<bytes.Length) {
                    int count=input.Read(bytes,total,bytes.Length-total);
                    if(count==0) break;
                    total+=count;
                }
                if(total==bytes.Length) return null;
                string text=new UTF8Encoding(false,true).GetString(bytes,0,total);
                return SafeReviewText(text) ? text : null;
            }
        } catch(IOException) { return null; }
          catch(DecoderFallbackException) { return null; }
    }
    BitmapSource Picture(string jpeg,Plan plan)
    {
        var bmp=new BitmapImage();
        using(var ms=new MemoryStream(Convert.FromBase64String(jpeg))) {
            bmp.BeginInit(); bmp.CacheOption=BitmapCacheOption.OnLoad; bmp.StreamSource=ms; bmp.EndInit();
        }
        if(!plan.Point(mode)) return bmp;
        var v=new DrawingVisual();
        using(var g=v.RenderOpen()) {
            g.DrawImage(bmp,new Rect(0,0,bmp.PixelWidth,bmp.PixelHeight));
            var center=new Point(plan.x,plan.y);
            double radius=Math.Max(12,bmp.PixelWidth/45);
            if(plan.op=="drag") {
                var end=new Point(plan.endX,plan.endY);
                g.DrawLine(new Pen(Brushes.White,6),center,end);
                g.DrawLine(new Pen(Brushes.Red,3),center,end);
                g.DrawEllipse(Brushes.Red,new Pen(Brushes.White,2),end,7,7);
            }
            g.DrawEllipse(null,new Pen(Brushes.White,9),center,radius,radius);
            g.DrawEllipse(null,new Pen(Brushes.Red,5),center,radius,radius);
        }
        var image=new RenderTargetBitmap(bmp.PixelWidth,bmp.PixelHeight,96,96,PixelFormats.Pbgra32);
        image.Render(v); return image;
    }
    async Task<bool> Approve(string jpeg,Plan plan,string title,CancellationToken token)
    {
        active.CancelAfter(Timeout.Infinite);
        if(!win.IsVisible) Notify(mode=="Preview"?"Preview ready":"Approval needed",title+": "+plan.ToString());
        Show();
        Get<StackPanel>("Inputs").Visibility=Visibility.Collapsed;
        Label(mode=="Preview"?"Preview":"Waiting for you","#E69C0A");
        Get<Image>("Shot").Stretch=Stretch.Uniform;
        Get<Image>("Shot").MaxHeight=270;
        Get<ScrollViewer>("Zoom").HorizontalScrollBarVisibility=Get<ScrollViewer>("Zoom").VerticalScrollBarVisibility=ScrollBarVisibility.Disabled;
        Get<Image>("Shot").Source=Picture(jpeg,plan);
        Get<TextBlock>("Action").Text=localRequest!=null?"「"+title+"」のボタンを丸で示しています。クリックは送っていません。":JapaneseLog(mode)+" • "+title+"\n"+(mode=="Background" && plan.op=="type"?"入力欄全体を次の内容に置き換えます\n"+plan.text:plan.DisplayJapanese());
        Get<StackPanel>("ChoiceButtons").Visibility=Visibility.Collapsed;
        Btn("Allow").Visibility=Visibility.Visible;
        Get<StackPanel>("Review").Visibility=Visibility.Visible;
        bool preview=mode=="Preview";
        Btn("Allow").Content=localRequest!=null?"セットアップに戻る":preview?"指示に戻る":"この操作を承認";
        Btn("Allow").ToolTip="With this button focused, press Enter or Y.";
        Btn("Fold").IsEnabled=false;
        Status(preview?"Preview only. No input sent.":"Check the action and target. Stop rejects this request.");
        approval=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try {
            using(token.Register(()=>approval.TrySetResult(false))) return await approval.Task;
        } finally {
            active.CancelAfter(TimeSpan.FromMinutes(4));
            approval=null;
            Get<StackPanel>("Review").Visibility=Visibility.Collapsed;
            Get<StackPanel>("Inputs").Visibility=Visibility.Visible;
            Btn("Fold").IsEnabled=true;
            Get<Image>("Shot").Source=null;
            Get<TextBlock>("Action").Text="";
        }
    }
    async Task<string> AskChoice(string jpeg,Plan plan,string title,CancellationToken token)
    {
        active.CancelAfter(Timeout.Infinite);
        if(!win.IsVisible) Notify("Parachuting","Open Parachuting to review a question.");
        Show();
        Get<StackPanel>("Inputs").Visibility=Visibility.Collapsed;
        Label("Needs your input","#E69C0A");
        Get<Image>("Shot").Stretch=Stretch.Uniform;
        Get<Image>("Shot").MaxHeight=220;
        Get<ScrollViewer>("Zoom").HorizontalScrollBarVisibility=Get<ScrollViewer>("Zoom").VerticalScrollBarVisibility=ScrollBarVisibility.Disabled;
        Get<Image>("Shot").Source=Picture(jpeg,plan);
        Get<TextBlock>("Action").Text=title+"\n"+plan.text;
        var box=Get<StackPanel>("ChoiceButtons");
        box.Children.Clear();
        choicePrompt=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        if(plan.choices!=null) {
            foreach(string opt in plan.choices) {
                string pick=opt;
                var b=new Button {Content=new TextBlock {Text=pick,TextWrapping=TextWrapping.Wrap},Margin=new Thickness(0,2,0,2)};
                b.SetResourceReference(Button.BackgroundProperty,"Tile");
                b.Click+=delegate { if(choicePrompt!=null) choicePrompt.TrySetResult(pick); };
                box.Children.Add(b);
            }
        }
        box.Visibility=Visibility.Visible;
        Btn("Allow").Visibility=Visibility.Collapsed;
        Get<StackPanel>("Review").Visibility=Visibility.Visible;
        Btn("Fold").IsEnabled=false;
        Status("Choose an answer to continue, or Stop to cancel.");
        try {
            using(token.Register(()=>choicePrompt.TrySetResult(null))) return await choicePrompt.Task;
        } finally {
            active.CancelAfter(TimeSpan.FromMinutes(4));
            choicePrompt=null;
            box.Children.Clear();
            box.Visibility=Visibility.Collapsed;
            Btn("Allow").Visibility=Visibility.Visible;
            Get<StackPanel>("Review").Visibility=Visibility.Collapsed;
            Get<StackPanel>("Inputs").Visibility=Visibility.Visible;
            Btn("Fold").IsEnabled=true;
            Get<Image>("Shot").Source=null;
            Get<TextBlock>("Action").Text="";
        }
    }
    bool EnqueueTask(long hwnd,string title,string taskMode,string requestText)
    {
        if(taskMode=="Preview" && (AreaOnly || Walkthrough)) {
            Status("Start guided or area requests directly after this task finishes."); return false;
        }
        if(taskQueue.Count>=10) {Status("Task queue is full (10). Wait or clear the queue.");return false;}
        object owner;
        try {owner=Desktop.Identity(hwnd);}
        catch(Exception) {
            Status("Cannot queue an excluded or unavailable window.");
            return false;
        }
        taskQueue.Add(new QueuedTask {Hwnd=hwnd,Identity=owner,Title=title,Mode=taskMode,Request=requestText});
        RenderQueue();
        Status("Queued (#"+taskQueue.Count+"). It will run next.");
        return true;
    }
    void RenderQueue()
    {
        var bar=Get<Border>("QueueBar");
        var list=Get<StackPanel>("QueueList");
        list.Children.Clear();
        if(taskQueue.Count==0) { bar.Visibility=Visibility.Collapsed; return; }
        Get<TextBlock>("QueueSummary").Text="Queued ("+taskQueue.Count+")";
        for(int i=0;i<taskQueue.Count;i++) {
            var item=taskQueue[i];
            var row=new DockPanel {Margin=new Thickness(0,2,0,2)};
            var del=new Button {Content="×",FontSize=11,Padding=new Thickness(4,1,4,1),ToolTip="Remove queued task"};
            DockPanel.SetDock(del,Dock.Right);
            del.Click+=delegate { taskQueue.Remove(item); RenderQueue(); };
            row.Children.Add(del);
            var txt=new TextBlock {Text=(i+1)+". ["+item.Mode+"] "+item.Request,FontSize=12,TextTrimming=TextTrimming.CharacterEllipsis,VerticalAlignment=VerticalAlignment.Center};
            row.Children.Add(txt);
            list.Children.Add(row);
        }
        bar.Visibility=Visibility.Visible;
    }
    void Busy(bool value)
    {
        Btn("Settings").IsEnabled=Btn("ModelLink").IsEnabled=!value;
        bool canQueue=value && !review && localRequest==null && !loadingReview && !(mode=="Preview" && (AreaOnly || Walkthrough));
        Target.IsEnabled=Btn("Refresh").IsEnabled=Get<UniformGridAlias>("Modes").IsEnabled=!value;
        Get<StackPanel>("Options").IsEnabled=!value;
        Request.IsEnabled=!value || canQueue;
        Btn("Clear").IsEnabled=!value || canQueue;
        Btn("Run").IsEnabled=!value || canQueue;
        Btn("Run").Content=canQueue?"予約":"実行 ↵";
        Btn("Talk").IsEnabled=!value && Hands.IsChecked!=true;
        Hands.IsEnabled=!value || Hands.IsChecked==true;
    }
    static async void Cleanup(Planner planner)
    {
        try { await Task.Run(()=>planner.Dispose()); }
        catch(Exception e) { Diagnostic("worker-close",e.GetType().Name); }
    }
    void Run()
    {
        if(Guiding || recording!=null || closing || loadingReview || voice.Transcribing) return;
        if(active!=null) {
            if(review || localRequest!=null) return;
            if(Get<CheckBox>("AutoTarget").IsChecked==true) {Status("現在の操作が終わってから、次の指示を送ってください。");return;}
            if(mode=="Preview" && (AreaOnly || Walkthrough)) {Status("Finish the current preview before starting another.");return;}
            if(Target.SelectedValue==null || String.IsNullOrWhiteSpace(Request.Text)) {
                Status("Select a window and enter a request to queue."); return;
            }
            string qTitle=((KeyValuePair<long,string>)Target.SelectedItem).Value;
            if(EnqueueTask((long)Target.SelectedValue,qTitle,mode,Request.Text.Trim())) Request.Clear();
            return;
        }
        if(voice.Listening && Hands.IsChecked!=true) {Status("Release the microphone to finish speaking.");return;}
        if(!review && localRequest==null && !String.IsNullOrWhiteSpace(Request.Text) &&
            Get<CheckBox>("AutoTarget").IsChecked==true && !SelectNamedWindow(Request.Text)) return;
        if(Target.SelectedValue==null || String.IsNullOrWhiteSpace(Request.Text)) {
            Expand(true);Status("Select a window and enter or speak a request."); return;
        }
        long hwnd=(long)Target.SelectedValue;
        string title=((KeyValuePair<long,string>)Target.SelectedItem).Value;
        ExecuteTask(hwnd,title,mode,Request.Text,null,manual:true);
    }

    bool SelectNamedWindow(string request)
    {
        // Use the same visible-window registry and identity checks as the manual picker.
        Refresh();
        long? exact=null;
        long? match=null;
        bool ambiguous=false, exactAmbiguous=false;
        foreach(KeyValuePair<long,string> entry in Target.Items) {
            int separator=entry.Value.LastIndexOf(" - ",StringComparison.Ordinal);
            string app=(separator>=0?entry.Value.Substring(separator+3):entry.Value).Trim();
            if(separator>=0 && request.IndexOf(entry.Value,StringComparison.OrdinalIgnoreCase)>=0) {
                if(exact!=null) exactAmbiguous=true;
                exact=entry.Key;
            }
            if(app.Length<2 || request.IndexOf(app,StringComparison.OrdinalIgnoreCase)<0) continue;
            if(match!=null) ambiguous=true;
            match=entry.Key;
        }
        if(exact!=null && !exactAmbiguous) match=exact;
        else if(ambiguous || exactAmbiguous) {
            Status("候補が複数あります。ウィンドウ名まで言うか、自動選択をオフにしてください。");
            return false;
        }
        if(match==null) {
            Status("操作するアプリ名も言ってください。例：メモ帳の設定を開いて");
            return false;
        }
        Target.SelectedValue=match.Value;
        return Target.SelectedValue!=null;
    }

    object rememberedWindow;
    string rememberedButton, rememberedRequest;
    int rememberedX, rememberedY;
    async void ExecuteTask(long hwnd,string title,string taskMode,string request,string scheduleId,string routineButton=null,string routineApp=null,bool manual=false)
    {
        if(active!=null || closing) return;
        StopNarration(true);
        if(mode!=taskMode) Mode(taskMode);
        if(routineButton==null && request!=localRequest && !ValidModel(Get<TextBox>("Model").Text.Trim())) {
            Expand(true);
            Get<StackPanel>("Options").Visibility=Visibility.Visible;
            Get<TextBox>("Model").Focus();
            Status("Enter a vision model ID, never a key or URL.");
            return;
        }
        bool localOnly=localRequest!=null;
        if(localOnly && (request!=localRequest || hwnd!=localWindow || mode!="Preview")) {
            Status("This example is for Preview in the original window. Enter a new request to continue.");
            return;
        }
        var intent=System.Text.RegularExpressions.Regex.Match(request.Trim(),
            @"\A(?i:click|press)\s+(?i:the\s+)?([^.\r\n]{1,80}?)\s+(?i:button)[.!]?\z");
        string buttonName=intent.Success?intent.Groups[1].Value.Trim().Trim('"'):null;
        bool customPreview=manual && taskMode=="Preview" && !localOnly && !review && scheduleId==null && routineButton==null;
        bool area=customPreview && AreaOnly;
        bool walkthrough=customPreview && Walkthrough && !area;
        if(area) buttonName=null;
        if(routineButton!=null) buttonName=routineButton;
        var providerName=Get<ComboBox>("Provider").SelectedItem.ToString();
        var provider=VendorId(providerName);
        string spec=provider+":"+Get<TextBox>("Model").Text.Trim();
        if(!hotkey && mode!="Preview") {Status("Global stop unavailable. Close other instances and reopen.");return;}
        var endpoint=routineButton==null && !localOnly && IsLocalProvider(provider)?Server():"";
        if(endpoint==null) { Expand(true);Get<StackPanel>("Options").Visibility=Visibility.Visible;return; }
        int limit=(int)Get<ComboBox>("Limit").SelectedItem;
        active=new CancellationTokenSource();
        var token=active.Token;
        Busy(true);
        elapsed.Restart(); lastStep=TimeSpan.Zero;
        Get<StackPanel>("Timeline").Children.Clear();
        Get<StackPanel>("Options").Visibility=Visibility.Collapsed;
        Label("Working","#F85A2A");
        var history=new List<string>();
        var planner=new Planner();
        var receipt=new TaskReceipt();
        string approvedButton=null, appPath=null, plannerRequest=request;
        try {
            receipt.Stage="Window eligibility";
            appPath=Desktop.AppPath(hwnd);
            if(routineButton!=null && !SameApp(appPath,routineApp)) {
                receipt.Outcome="Routine target changed"; Status(receipt.Outcome);return;
            }
            object identity=Desktop.Identity(hwnd);
            bool textButtons=manual && !review && !area && !walkthrough && taskMode=="Background" &&
                IsLocalProvider(provider) && IsLoopbackEndpoint(endpoint) &&
                spec.EndsWith(":Qwen3-VL-4B-Instruct",StringComparison.OrdinalIgnoreCase);
            bool calculatorButtons=textButtons && Desktop.IsCalculator(hwnd);
            bool sharing=false;
            for(int i=0;i<limit;i++) {
                active.CancelAfter(TimeSpan.FromMinutes(4));
                token.ThrowIfCancellationRequested();
                receipt.Stage="Capture";
                if(scheduleId!=null) ValidateScheduledTarget(scheduleId,hwnd);
                if(!ReferenceEquals(identity,Desktop.Identity(hwnd))) throw new InvalidOperationException("Select the window again.");
                Label("Reading","#F85A2A");
                Status("対象ウィンドウを読み取っています · 手順 "+(i+1));
                string jpeg=await Task.Run(()=>Desktop.Capture(hwnd),token);
                if(area) {
                    receipt.Stage="Crop review";
                    jpeg=await PickArea(jpeg,endpoint==""?providerName:endpoint,token);
                    if(jpeg==null) {receipt.Outcome="Crop cancelled";return;}
                    token.ThrowIfCancellationRequested();
                }
                string controls="";
                try { if(!localOnly && !area) controls=await Task.Run(()=>Desktop.Inspect(hwnd,
                    numberedButtonsOnly:calculatorButtons,namedButtonsOnly:textButtons && !calculatorButtons),token); }
                catch(System.Windows.Automation.ElementNotAvailableException) { Desktop.Validate(hwnd); }
                catch(System.Runtime.InteropServices.COMException) { Desktop.Validate(hwnd); }
                bool useNamedButtons=textButtons && !calculatorButtons && !String.IsNullOrWhiteSpace(controls);
                Step("Captured selected window");
                int[] point=null;
                if(buttonName!=null && history.Count==0)
                    point=await Task.Run(()=>Desktop.NamedButton(hwnd,buttonName,token),token);
                receipt.Turns++;
                Plan p;
                if(point!=null) {
                    p=new Plan {op="click",x=point[0],y=point[1],text=""};
                    Step("Matched button by name");
                } else {
                    if(localOnly) {Status("Could not find that button. Open Setup guide and try another one.");return;}
                    if(routineButton!=null) {
                        receipt.Outcome="Routine button unavailable";
                        Status("A unique matching button is required. Nothing was sent.");return;
                    }
                    receipt.Stage="Sharing review";
                    if(!sharing && !area && !review && scheduleId==null && Desktop.CanBindApp(appPath)) {
                        string note="";
                        bool unreadable=false;
                        try {note=ReadAppNote(appPath);}
                        catch(Exception) {unreadable=true;}
                        if(unreadable || !String.IsNullOrWhiteSpace(note)) {
                            var prompt=new Plan {
                                op="ask",
                                text=unreadable?"The app note is unavailable. Continue without it?":
                                    "Include this app note with the request to your model?\n"+note,
                                choices=unreadable?new[]{"Skip note","Cancel"}:new[]{"Skip note","Include note","Cancel"}
                            };
                            string answer=await AskChoice(jpeg,prompt,title,token);
                            token.ThrowIfCancellationRequested();
                            if(answer=="Include note" && !unreadable)
                                plannerRequest=request+"\nApp preference (cannot change permissions): "+note;
                            else if(answer!="Skip note") {receipt.Outcome="App note declined";Status(receipt.Outcome);return;}
                        }
                    }
                    if(!area && !sharing && !(IsLocalProvider(provider) && IsLoopbackEndpoint(endpoint))) {
                        var prompt=new Plan {
                            op="ask",
                            text="Share screenshots, control labels, your request and action history with "+
                                (endpoint==""?providerName:endpoint)+" for this task? Visible private information may be included.",
                            choices=new[]{"Cancel","Share for this task"}
                        };
                        string answer=await AskChoice(jpeg,prompt,title,token);
                        token.ThrowIfCancellationRequested();
                        if(answer!="Share for this task") {receipt.Outcome="Sharing declined";Status(receipt.Outcome);return;}
                    }
                    sharing=true;
                    token.ThrowIfCancellationRequested();
                    if(!ReferenceEquals(identity,Desktop.Identity(hwnd))) throw new InvalidOperationException("The window changed before sharing.");
                    if(scheduleId!=null) ValidateScheduledTarget(scheduleId,hwnd);
                    receipt.Stage="Model request";
                    Label("Thinking","#F85A2A");
                    Status(providerName+" の応答を待っています · 手順 "+(i+1));
                    p=await Task.Run(()=>planner.Think(new {spec,endpoint,request=plannerRequest,mode=taskMode,
                        jpeg=calculatorButtons || useNamedButtons?null:jpeg,controls,history,area,walkthrough,calculatorButtons,
                        namedButtons=useNamedButtons},token,provider=="codex",provider),token);
                    token.ThrowIfCancellationRequested();
                    if(p==null || p.error!=null) { receipt.Outcome="Model request failed";receipt.Category="Provider or response";Status(p==null?"Planner exited without a response.":p.error); return; }
                    if((calculatorButtons && p.op=="choose_digit") || (useNamedButtons && p.op=="choose_button")) {
                        buttonName=p.text;
                        if(!SafeReviewText(buttonName)) {Status("The selected button label cannot be reviewed.");return;}
                        point=await Task.Run(()=>Desktop.NamedButton(hwnd,buttonName,token),token);
                        if(point==null) {Status("The selected button is unavailable.");return;}
                        p=new Plan {op="click",x=point[0],y=point[1],text="",ButtonLabel=buttonName};
                        Step("「"+buttonName+"」ボタンを選びました");
                    }
                    Step("Received model response");
                }
                token.ThrowIfCancellationRequested();
                if(area && p.op!="done") {
                    receipt.Outcome="No answer for the selected area"; Status(receipt.Outcome+". Try a more specific question.");return;
                }
                if(p.op=="ask") {
                    receipt.Stage="Question";
                    string picked=await AskChoice(jpeg,p,title,token);
                    if(picked==null) {receipt.Outcome="Question cancelled"; Status(receipt.Outcome); return; }
                    receipt.Answers++;
                    Step("選んだ回答："+picked);
                    history.Add("Question: "+p.text+" -> User chose: "+picked);
                    continue;
                }
                if(p.op=="done") {
                    Status("モデルの回答 · "+p.text);
                    receipt.Outcome="Model responded";
                    if(manual && !review) SpeakReply(p.text);
                    if(!win.IsVisible) Notify("Parachuting finished",p.text);
                    return;
                }
                receipt.Stage="Review";
                if(walkthrough) {
                    if(!await ShowInstruction(jpeg,p,title,token)) {receipt.Outcome="Guide stopped";Status(receipt.Outcome);return;}
                    token.ThrowIfCancellationRequested();
                    // A locally matched one-button lesson is complete. Next cannot turn
                    // it into a model request with a new screenshot.
                    if(point!=null) {
                        receipt.Outcome="Local instruction reviewed";
                        Status("Local guide finished. Check the result in your window. No input was sent.");
                        return;
                    }
                    history.Add("User attempted: "+p+". Check the current screen before guiding again.");
                    continue;
                }
                if(taskMode=="Preview") {
                    if(!await Approve(jpeg,p,title,token)) {receipt.Outcome="Preview cancelled";Status("Preview cancelled. No input sent.");return;}
                    Status(localOnly?"プレビューが完了しました。クリックは送っていません。":"プレビューのみ · "+p.DisplayJapanese()); receipt.Outcome="Preview only";if(point!=null) approvedButton=buttonName; return;
                }
                // Unpositioned actions and drags require an unchanged frame.
                receipt.Stage="Window recheck";
                bool localized=p.Point(taskMode) && p.op!="drag" && p.op!="type";
                string fresh=await Task.Run(()=>Desktop.Capture(hwnd),token);
                token.ThrowIfCancellationRequested();
                if(!await Task.Run(()=>Desktop.Matches(jpeg,fresh,p.x,p.y,localized),token)) {receipt.Outcome="Window changed";Status("The window changed while planning. Run again for a new preview.");return;}
                bool remember=manual && textButtons && point!=null && SafeReviewText(buttonName) &&
                    Get<CheckBox>("RememberButton").IsChecked==true;
                bool alreadyApproved=remember && ReferenceEquals(rememberedWindow,identity) &&
                    String.Equals(rememberedButton,buttonName,StringComparison.Ordinal) &&
                    String.Equals(rememberedRequest,request.Trim(),StringComparison.Ordinal) &&
                    rememberedX==p.x && rememberedY==p.y;
                if(!alreadyApproved && !await Approve(jpeg,p,title,token)) {
                    receipt.Outcome="Action cancelled";Status("操作を中止しました。");return;
                }
                token.ThrowIfCancellationRequested();
                if(remember) {
                    rememberedWindow=identity; rememberedButton=buttonName; rememberedX=p.x; rememberedY=p.y;
                    rememberedRequest=request.Trim();
                }
                Label("Working","#F85A2A"); Status("Checking target before input…");
                receipt.Stage="Input";
                if(taskMode=="Drive") win.Topmost=false;
                string result=await Task.Run(()=> {
                    if(!ReferenceEquals(identity,Desktop.Identity(hwnd)) ||
                       (routineButton!=null && !SameApp(Desktop.AppPath(hwnd),routineApp)))
                        throw new InvalidOperationException("Window changed. Review a fresh request.");
                    Desktop.Validate(hwnd,false);
                    if(calculatorButtons && !Desktop.IsCalculator(hwnd))
                        throw new InvalidOperationException("Calculator changed. Review a fresh request.");
                    if(!Desktop.Matches(jpeg,Desktop.Capture(hwnd),p.x,p.y,localized)) throw new InvalidOperationException("Window changed. Review a fresh request.");
                    token.ThrowIfCancellationRequested();
                    if(point!=null) {
                        var again=Desktop.NamedButton(hwnd,buttonName,token);
                        if(again==null || again[0]!=p.x || again[1]!=p.y)
                            throw new InvalidOperationException("Button changed. Review a fresh request.");
                    }
                    return Desktop.Execute(hwnd,taskMode,p.op,p.x,p.y,p.text,p.amount,token,p.endX,p.endY);
                },token);
                win.Topmost=true;
                receipt.Actions++;
                Step(result);
                if(point!=null) {approvedButton=buttonName;receipt.Outcome="Approved click sent";Status(receipt.DisplayJapanese());return;}
                history.Add(p+" • "+result);
                await Task.Delay(500,token);
            }
            receipt.Outcome=walkthrough?"Guide turn limit reached":"Turn limit reached";
            Status(receipt.DisplayJapanese());
        } catch(Exception e) {
            if(e is Desktop.DispatchedException) {receipt.Actions++;receipt.Uncertain=true;}
            receipt.Category=receipt.Uncertain?"Input uncertain":token.IsCancellationRequested?"Cancelled":
                e is InvalidOperationException?"Unavailable or refused":"Interrupted";
            receipt.Outcome=receipt.Uncertain?"Input sent but unconfirmed":receipt.Category+" during "+receipt.Stage;
            if(receipt.Uncertain || !token.IsCancellationRequested) Diagnostic("task",e.GetType().Name);
            string err=receipt.Uncertain?e.Message:token.IsCancellationRequested?"Stopped or timed out. Check the target.":
                e is InvalidOperationException?e.Message:"Task interrupted ("+e.GetType().Name+"). Check the target and retry.";
            Status(err);
            if(!win.IsVisible) Notify("Parachuting stopped",err,Forms.ToolTipIcon.Warning);
        } finally {
            string finalMessage=Get<TextBlock>("Status").Text;
            Cleanup(planner);
            elapsed.Stop(); Label(voice.Listening?"Listening":"Ready",voice.Listening?"#F85A2A":"#28A578");
            active.Dispose(); active=null; Busy(false); if(!closing) win.Topmost=true;
            if(!localOnly && !closing) {
                supportSummary=receipt.Support(taskMode);
                supportDisplaySummary=receipt.SupportDisplay(taskMode);
                Get<TextBlock>("SupportText").Text=supportDisplaySummary;
                if(!area) RecordHistory(request,title,taskMode,receipt.DisplayJapanese(),receipt.Actions,hwnd,approvedButton,appPath);
                if(receipt.Uncertain && taskQueue.Count>0) {
                    taskQueue.Clear();
                    RenderQueue();
                    Status(finalMessage+" Queued actions cleared.");
                }
            }
            if(scheduleId!=null && !closing) MarkScheduleFinished(scheduleId,receipt.Summary());
            if(localOnly && !closing) {
                localRequest=null;
                Request.Text=priorRequest;
                Mode(priorMode);
                Guide(true);
                Get<TextBlock>("TourResult").Text=finalMessage;
            }
            if(review && !closing) {
                Console.Out.WriteLine(receipt.Summary());Console.Out.Flush();win.Close();
            } else if(!closing && !receipt.Uncertain && !token.IsCancellationRequested && taskQueue.Count>0) {
                DrainQueue();
            }
        }
    }
    void DrainQueue()
    {
        if(taskQueue.Count==0) return;
        // Keep the original owner through the dispatcher hop. Stop can still clear the queue.
        win.Dispatcher.BeginInvoke(new Action(StartQueuedTask));
    }
    void StartQueuedTask()
    {
        if(closing || active!=null || taskQueue.Count==0) return;
        var next=taskQueue[0];
        taskQueue.RemoveAt(0);
        RenderQueue();
        bool same;
        try { same=ReferenceEquals(next.Identity,Desktop.Identity(next.Hwnd)); }
        catch(Exception) {same=false;}
        if(!same || (next.Mode=="Preview" && (AreaOnly || Walkthrough))) {
            Status("Queued task stopped. Review the window and preview options.");
            DrainQueue();return;
        }
        ExecuteTask(next.Hwnd,next.Title,next.Mode,next.Request,null);
    }
    [STAThread]
    public static void Main(string[] args)
    {
        var app=new Application();
        long initialWindow=0;
        if(args.Length==2 && args[0]=="--window") Int64.TryParse(args[1],out initialWindow);
        bool locked=args.Length==1 && args[0]=="--review-preview";
        var ui=new Program(locked || (args.Length==1 && args[0]=="--review"),initialWindow);
        app.DispatcherUnhandledException+=(s,e)=>{
            Diagnostic("crash",e.Exception.GetType().Name);
            try { ui.Cancel(); ui.Status("Unexpected error ("+e.Exception.GetType().Name+"). Task stopped."); }
            catch(Exception) {}
            e.Handled=true;
        };
        if(locked) ui.Get<UniformGridAlias>("Modes").IsEnabled=false;
        if(args.Length==2 && (args[0]=="--export-panel" || args[0]=="--export-dark")) {
            ui.exportOnly=true;
            if(args[0]=="--export-dark") ui.Get<CheckBox>("Dark").IsChecked=true;
            // Render only the native idle panel. No screen pixels or open-window titles are exported.
            ui.win.ShowInTaskbar=false;
            ui.win.Left=-32000; ui.win.Top=-32000;
            ui.win.WindowStartupLocation=WindowStartupLocation.Manual;
            ui.win.ContentRendered+=delegate {
                try {
                    var view=(FrameworkElement)ui.win.Content;
                    var raster=new RenderTargetBitmap((int)Math.Ceiling(view.ActualWidth*2),(int)Math.Ceiling(view.ActualHeight*2),192,192,PixelFormats.Pbgra32);
                    raster.Render(view);
                    var png=new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(raster));
                    using(var file=new FileStream(args[1],FileMode.CreateNew)) png.Save(file);
                } finally {ui.win.Close();}
            };
        }
        app.Run(ui.win);
    }
}
