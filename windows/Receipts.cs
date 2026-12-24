using System;
using System.Windows;
using System.Windows.Controls;

partial class Program
{
    // Only locally defined labels and counters cross the support and MCP boundaries.
    // Planner replies, window titles, typed values and exception messages stay out.
    sealed class TaskReceipt
    {
        public int Turns, Answers, Actions;
        public string Stage="Starting", Outcome="Stopped", Category="None";
        public bool Uncertain;

        public string Summary()
        {
            return Outcome+" · "+Turns+" turns · "+Answers+" answers · "+Actions+" actions sent."+
                (Uncertain?" Input may be incomplete. Check the target.":Actions>0?" Check the target for results.":"");
        }
        public string Support(string taskMode)
        {
            return "Parachuting "+CurrentVersionTag()+" · "+taskMode+"\nStage: "+Stage+" · Error: "+Category+"\n"+Summary();
        }
        public string DisplayJapanese()
        {
            string outcome=Outcome==Category+" during "+Stage
                ? JapaneseLog(Stage)+"で"+JapaneseLog(Category)
                : JapaneseLog(Outcome);
            return outcome+" · 処理 "+Turns+" 回 · 回答 "+Answers+" 件 · 操作 "+Actions+" 件"+
                (Uncertain?"。結果を確認してください。":Actions>0?"。対象画面で結果を確認してください。":"。");
        }
        public string SupportDisplay(string taskMode)
        {
            return "Parachuting "+CurrentVersionTag()+" · "+JapaneseLog(taskMode)+
                "\n段階："+JapaneseLog(Stage)+" · エラー："+JapaneseLog(Category)+"\n"+DisplayJapanese();
        }
    }
    string supportSummary, supportDisplaySummary;
    void BindReceipts()
    {
        Btn("Support").Click+=delegate {
            var panel=Get<StackPanel>("SupportPanel");
            panel.Visibility=panel.Visibility==Visibility.Visible?Visibility.Collapsed:Visibility.Visible;
            Get<TextBlock>("SupportText").Text=supportDisplaySummary ?? ("Parachuting "+CurrentVersionTag()+" · 完了した操作はありません。");
        };
        Btn("CopySupport").Click+=delegate {
            try {
                Clipboard.SetText(supportSummary ?? ("Parachuting "+CurrentVersionTag()+" · No completed task yet."));
                Status("診断情報をコピーしました。送信はしていません。");
            } catch(System.Runtime.InteropServices.ExternalException) {
                Status("クリップボードを使用できません。もう一度コピーしてください。");
            }
        };
    }
}
