using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

partial class Program
{
    sealed class TaskRecord
    {
        public DateTime Time;
        public string Request, Title, Mode, Summary;
        public int Steps;
        public long Hwnd;
        public string App, Button;
    }

    readonly List<TaskRecord> taskHistory = new List<TaskRecord>();

    void BindHistory()
    {
        Btn("HistoryBtn").ToolTip="Recent tasks, saved routines and app notes";
        Btn("ClearHistory").ToolTip="Clear recent tasks only";
        Btn("HistoryBtn").Click+=delegate {
            var panel=Get<Border>("HistoryPanel");
            panel.Visibility=panel.Visibility==Visibility.Visible?Visibility.Collapsed:Visibility.Visible;
            if(panel.Visibility==Visibility.Visible) RenderHistory();
        };
        Btn("ClearHistory").Click+=delegate {
            taskHistory.Clear();
            RenderHistory();
        };
    }

    void RecordHistory(string request,string title,string taskMode,string summary,int steps,long hwnd,string approvedButton=null,string appPath=null)
    {
        if(String.IsNullOrWhiteSpace(request)) return;
        taskHistory.Insert(0,new TaskRecord {
            Time=DateTime.Now, Request=request.Trim(), Title=title ?? "",
            Mode=taskMode ?? "Preview", Summary=(summary ?? "").Trim(),
            Steps=steps, Hwnd=hwnd, App=appPath, Button=approvedButton
        });
        if(taskHistory.Count>20) taskHistory.RemoveRange(20,taskHistory.Count-20);
        if(Get<Border>("HistoryPanel").Visibility==Visibility.Visible) RenderHistory();
    }

    void RenderHistory()
    {
        var list=Get<StackPanel>("HistoryList");
        list.Children.Clear();
        if(!review) RenderLibrary(list);
        Get<TextBlock>("HistoryEmpty").Visibility=taskHistory.Count==0?Visibility.Visible:Visibility.Collapsed;
        foreach(var rec in taskHistory) {
            var item=rec;
            var card=new Border {
                CornerRadius=new CornerRadius(7), Padding=new Thickness(7,5,7,5),
                Margin=new Thickness(0,3,0,3)
            };
            card.SetResourceReference(Border.BackgroundProperty,"Surface");
            var stack=new StackPanel();
            var top=new DockPanel();
            var rerun=new Button {Content="Reuse",FontSize=11,Padding=new Thickness(6,2,6,2),ToolTip="Load this request into the input box"};
            rerun.SetResourceReference(Button.BackgroundProperty,"Tile");
            if(!review && !String.IsNullOrEmpty(item.Button) && Desktop.CanBindApp(item.App)) {
                rerun.Content="Review";
                rerun.ToolTip="Find this button again in the selected app and review it in the current mode.";
            }
            DockPanel.SetDock(rerun,Dock.Right);
            rerun.Click+=delegate {
                if(!HistoryReady()) return;
                if(!review && !String.IsNullOrEmpty(item.Button) && Desktop.CanBindApp(item.App)) {
                    ReviewRoutine(new LibraryEntry {App=item.App,Button=item.Button});
                    return;
                }
                Request.Text=item.Request;
                if(!review) Mode(item.Mode);
                Refresh();
                Target.SelectedIndex=-1;
                try {
                    if(Desktop.CanBindApp(item.App) && SameApp(item.App,Desktop.AppPath(item.Hwnd)))
                        Target.SelectedValue=item.Hwnd;
                } catch(Exception) { Status("Choose the window again before running this request."); }
                Get<Border>("HistoryPanel").Visibility=Visibility.Collapsed;
                Request.Focus();
            };
            top.Children.Add(rerun);
            if(!review && SafeReviewText(item.Button) && Desktop.CanBindApp(item.App)) {
                var save=LibraryButton("Save routine",delegate {
                    if(HistoryReady()) SaveRoutine(item.App,item.Button);
                });
                DockPanel.SetDock(save,Dock.Right);
                top.Children.Add(save);
            }
            var meta=new TextBlock {
                Text=item.Time.ToString("HH:mm")+" · "+JapaneseLog(item.Mode)+" · "+item.Title,
                FontSize=11, TextTrimming=TextTrimming.CharacterEllipsis, VerticalAlignment=VerticalAlignment.Center
            };
            meta.SetResourceReference(TextBlock.ForegroundProperty,"Muted");
            top.Children.Add(meta);
            stack.Children.Add(top);
            stack.Children.Add(new TextBlock {
                Text=item.Request, FontSize=12, FontWeight=FontWeights.SemiBold,
                TextTrimming=TextTrimming.CharacterEllipsis, Margin=new Thickness(0,2,0,1)
            });
            if(!String.IsNullOrEmpty(item.Summary)) {
                var sum=new TextBlock {
                    Text=item.Summary, FontSize=11, TextWrapping=TextWrapping.Wrap, MaxHeight=42,
                    TextTrimming=TextTrimming.CharacterEllipsis
                };
                sum.SetResourceReference(TextBlock.ForegroundProperty,"Muted");
                stack.Children.Add(sum);
            }
            card.Child=stack;
            list.Children.Add(card);
        }
    }
}
