using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

partial class Program
{
    readonly Stopwatch elapsed = new Stopwatch();
    readonly DispatcherTimer pulse = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
    TimeSpan lastStep, lastEscape;
    bool shortcutHeld, escapeDown, shortcutRegistered;
    [DllImport("user32")] static extern short GetAsyncKeyState(int key);

    void Options()
    {
        if(active!=null || loadingReview) return;
        if(Guiding) Guide(false);
        Expand(true);
        var panel=Get<StackPanel>("Options");
        panel.Visibility=panel.Visibility==Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }
    void Label(string label, string color)
    {
        Get<TextBlock>("Mic").Text=JapaneseLog(label);
        Get<Ellipse>("Dot").Fill=new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
    }
    void UpdateModel()
    {
        var model=Get<TextBox>("Model").Text.Trim();
        Btn("ModelLink").Content=Get<ComboBox>("Provider").SelectedItem+"  ·  "+(model.Length==0?"Choose model":model);
    }
    void Theme(bool dark)
    {
        string[] keys={"Surface","Tile","Ink","Muted","Rule","Accent","Danger"};
        string[] colors=dark?new[]{"#1E2027","#15171D","#F3F4F7","#B1B7C3","#393C45","#FF7247","#FF7890"}
                            :new[]{"#FFFFFF","#F1F2F4","#181A21","#565E6D","#DADCE1","#EC4C20","#D1274B"};
        for(int i=0;i<keys.Length;i++) win.Resources[keys[i]]=new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i]));
        Mode(mode);
    }
    void Step(string title)
    {
        if(!elapsed.IsRunning) return;
        var list=Get<StackPanel>("Timeline");
        var row=new DockPanel {Margin=new Thickness(0,6,0,0)};
        var duration=new TextBlock { Text=(elapsed.Elapsed-lastStep).TotalSeconds.ToString("0.0")+" 秒", FontFamily=new FontFamily("Consolas"), FontSize=12,VerticalAlignment=VerticalAlignment.Center };
        lastStep=elapsed.Elapsed;
        duration.SetResourceReference(TextBlock.ForegroundProperty,"Muted");
        DockPanel.SetDock(duration,Dock.Right);
        row.Children.Add(duration);
        var tick=new TextBlock {Text="✓",Margin=new Thickness(0,0,8,0),FontWeight=FontWeights.Bold};
        tick.SetResourceReference(TextBlock.ForegroundProperty,"Accent");
        row.Children.Add(tick);
        row.Children.Add(new TextBlock {Text=JapaneseLog(title), FontSize=13, TextTrimming=TextTrimming.CharacterEllipsis});
        list.Children.Add(row);
        if(list.Children.Count>6) list.Children.RemoveAt(0);
    }
    void Tick(object sender,EventArgs args)
    {
        if(elapsed.IsRunning) Get<TextBlock>("Elapsed").Text=elapsed.Elapsed.ToString(@"m\:ss");
        if(shortcutHeld && (GetAsyncKeyState(32)>=0 || GetAsyncKeyState(17)>=0)) {
            shortcutHeld=false; ReleaseSpeech();
        }
        // Poll only Escape during a task. Never collect a keyboard history.
        if(!Narrating && recording==null && active==null && !voice.Listening && !voice.Transcribing) { escapeDown=false;lastEscape=TimeSpan.Zero;return; }
        bool down=GetAsyncKeyState(27)<0;
        if(down && !escapeDown) {
            var now=TimeSpan.FromTicks((long)(Stopwatch.GetTimestamp()*(10000000.0/Stopwatch.Frequency)));
            if(lastEscape!=TimeSpan.Zero && (now-lastEscape).TotalSeconds<=1) Cancel();
            lastEscape=now;
        }
        escapeDown=down;
    }
    // WPF sizes are DIPs. Monitor working areas and SetWindowPos use physical pixels.
    [DllImport("user32")] static extern bool SetWindowPos(IntPtr h,IntPtr after,int x,int y,int w,int height,uint flags);
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr h,out Bounds box);
    [StructLayout(LayoutKind.Sequential)] struct Bounds { public int Left,Top,Right,Bottom; }
    bool exportOnly;
    void Fit()
    {
        if(exportOnly || closing || !win.IsVisible || win.WindowState!=WindowState.Normal) return;
        var h=new WindowInteropHelper(win).Handle;
        Bounds box;
        if(h==IntPtr.Zero || !GetWindowRect(h,out box)) return;
        var work=System.Windows.Forms.Screen.FromHandle(h).WorkingArea;
        double scale=HwndSource.FromHwnd(h).CompositionTarget.TransformToDevice.M22;
        win.MaxHeight=Math.Max(100,work.Height/scale-8);
        int x=Math.Max(work.Left,Math.Min(box.Left,work.Right-(box.Right-box.Left)));
        int y=Math.Max(work.Top,Math.Min(box.Top,work.Bottom-(box.Bottom-box.Top)));
        if(x!=box.Left || y!=box.Top) SetWindowPos(h,IntPtr.Zero,x,y,0,0,0x15);
    }
    void BindPanel()
    {
        win.SizeChanged+=delegate {win.Dispatcher.BeginInvoke(new Action(Fit),DispatcherPriority.Loaded);};
        Get<DockPanel>("Header").MouseLeftButtonDown+=(s,e)=>{
            if(e.ButtonState==MouseButtonState.Pressed && !(e.Source is Button)) {win.DragMove();Fit();}
        };
        Btn("Dismiss").Click+=delegate {win.Close();};
        Btn("Hide").Click+=delegate {win.WindowState=WindowState.Minimized;};
        Btn("Settings").Click+=delegate {Options();};
        Btn("ModelLink").Click+=delegate {Options();};
        Btn("Wave").Click+=delegate {
            if(active!=null || voice.Listening || loadingReview) return;
            var dialog=new Microsoft.Win32.OpenFileDialog {Filter="Wave audio (*.wav)|*.wav",CheckFileExists=true};
            if(dialog.ShowDialog(win)==true) voice.TranscribeFile(dialog.FileName);
        };
        Get<CheckBox>("Dark").Checked+=delegate {Theme(true);};
        Get<CheckBox>("Dark").Unchecked+=delegate {Theme(false);};
        Get<TextBox>("Model").TextChanged+=delegate {UpdateModel();};
        UpdateModel();
        Target.SelectionChanged+=delegate {
            Get<TextBlock>("Pick").Visibility=Target.SelectedIndex<0?Visibility.Visible:Visibility.Collapsed;
            if(Target.SelectedIndex>=0 && !loadingReview) Status("Ready for your request.");
        };
        Request.TextChanged+=delegate {
            var empty=Request.Text.Length==0;
            Get<TextBlock>("Empty").Visibility=empty?Visibility.Visible:Visibility.Collapsed;
            Btn("Clear").Visibility=empty?Visibility.Collapsed:Visibility.Visible;
        };
        Btn("Clear").Visibility=Visibility.Collapsed;
        Request.PreviewKeyDown+=(s,e)=>{
            if(e.Key==Key.Enter && (Keyboard.Modifiers==ModifierKeys.None || Keyboard.Modifiers==ModifierKeys.Control)) {
                e.Handled=true;if(!e.IsRepeat) Run();
            }
        };
        Get<Image>("Shot").MouseLeftButtonUp+=delegate {
            var shot=Get<Image>("Shot");
            var zoom=Get<ScrollViewer>("Zoom");
            bool enlarge=shot.Stretch==Stretch.Uniform;
            zoom.HorizontalScrollBarVisibility=zoom.VerticalScrollBarVisibility=enlarge?ScrollBarVisibility.Auto:ScrollBarVisibility.Disabled;
            shot.MaxHeight=enlarge?Double.PositiveInfinity:270;
            shot.Stretch=shot.Stretch==Stretch.Uniform?Stretch.None:Stretch.Uniform;
        };
        var shortcut=Get<CheckBox>("Shortcut");
        shortcut.Checked+=delegate {
            shortcutRegistered=RegisterHotKey(new WindowInteropHelper(win).Handle,2,0x4002,32);
            if(!shortcutRegistered) {shortcut.IsChecked=false; Status("Ctrl+Space is in use. Hold the microphone button instead.");}
        };
        shortcut.Unchecked+=delegate {
            if(shortcutRegistered) UnregisterHotKey(new WindowInteropHelper(win).Handle,2);
            shortcutRegistered=false;
            if(shortcutHeld) {shortcutHeld=false;voice.Stop();}
        };
        win.Deactivated+=delegate {if(!shortcutHeld && Hands.IsChecked!=true && voice.Listening) voice.Stop();};
        pulse.Tick+=Tick; pulse.Start();
    }
}
