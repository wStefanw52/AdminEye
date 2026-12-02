using System;
using System.Diagnostics;
using System.IO;
using System.Drawing;
using System.Threading;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using System.Windows.Forms;


public class NodeWatchLauncher : Form {
 const string RunFilePrefix = "nodewatch-native-";
 const string SettingsSuffix = "|native";
 TextBox host = new TextBox(), name = new TextBox(), token = new TextBox(), log = new TextBox();
 Button start = new DarkButton(), stop = new DarkButton(); Process agent;
 static string LogFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,RunFilePrefix+"agent.log");
 static string StateFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,RunFilePrefix+"agent.pid");
 System.Windows.Forms.Timer refresh = new System.Windows.Forms.Timer();
 Label status = new Label();
 CheckBox autoRun = new CheckBox();
 Label autoStatus = new Label();
 static Color Bg=Color.FromArgb(15,20,25), Card=Color.FromArgb(26,33,48), Ink=Color.FromArgb(230,237,243), Muted=Color.FromArgb(155,169,188), Accent=Color.FromArgb(88,166,255);
 static string WatchFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,RunFilePrefix+"watch.pid");
 static string EventName(){return "Local\\NodeWatchStop_"+FolderKey();}
 public NodeWatchLauncher() {
 Text="AdminEye"; ClientSize=new Size(620,580); MinimumSize=new Size(600,600); StartPosition=FormStartPosition.CenterScreen;
 Icon=System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
 Font=new Font("Segoe UI",10); BackColor=Bg;ForeColor=Ink;AutoScaleMode=AutoScaleMode.Dpi;
 var root=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(20),ColumnCount=1,RowCount=7};
 foreach(float h in new float[]{60,188,52,34,30,32})root.RowStyles.Add(new RowStyle(SizeType.Absolute,h));root.RowStyles.Add(new RowStyle(SizeType.Percent,100));Controls.Add(root);
 var brandImage = Icon.ToBitmap();
 var header = new Panel { Dock = DockStyle.Fill };
 header.Controls.Add(new PictureBox {
     Image = brandImage, SizeMode = PictureBoxSizeMode.Zoom,
     Location = new Point(0, 3), Size = new Size(42, 42)
 });
 var heading = new Label {
     Text = "AdminEye", ForeColor = Accent, Font = new Font("Segoe UI", 22, FontStyle.Bold),
     AutoEllipsis = true, UseMnemonic = false, Size = new Size(510, 40),
     Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, Location = new Point(52, -4)
 };
 header.Controls.Add(heading);
 header.Controls.Add(new Label {
     Text = "Подключение компьютера к серверу", ForeColor = Muted, AutoSize = true,
     Location = new Point(54, 36)
 });
 root.Controls.Add(header, 0, 0);
 var fields=new TableLayoutPanel{Dock=DockStyle.Fill,BackColor=Card,Padding=new Padding(16),ColumnCount=2,RowCount=4};fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,160));fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));for(int i=0;i<3;i++)fields.RowStyles.Add(new RowStyle(SizeType.Absolute,40));fields.RowStyles.Add(new RowStyle(SizeType.Absolute,36));
 string[] labels={"&Сервер (IP или имя)","&Имя компьютера","&Токен сервера"};TextBox[] inputs={host,name,token};
 for(int i=0;i<3;i++){fields.Controls.Add(new Label{Text=labels[i],Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,TabIndex=i*2,ForeColor=Muted},0,i);inputs[i].Dock=DockStyle.Fill;inputs[i].Margin=new Padding(0,7,0,5);inputs[i].BackColor=Bg;inputs[i].ForeColor=Ink;inputs[i].BorderStyle=BorderStyle.FixedSingle;inputs[i].TabIndex=i*2+1;inputs[i].AccessibleName=labels[i].Replace("&","");fields.Controls.Add(inputs[i],1,i);}
 name.Text=Environment.MachineName;token.UseSystemPasswordChar=true;
 autoRun.Text="Подключаться при входе в Windows";autoRun.AutoSize=true;autoRun.Margin=new Padding(0,8,0,0);fields.Controls.Add(autoRun,0,3);fields.SetColumnSpan(autoRun,2);root.Controls.Add(fields,0,1);
 var actions=new TableLayoutPanel{Dock=DockStyle.Fill,Margin=Padding.Empty,ColumnCount=2};actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,60));actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,40));
 start.Text="Сохранить и подключиться";stop.Text="Остановить сейчас";StyleButton(start,true);StyleButton(stop,false);start.Dock=stop.Dock=DockStyle.Fill;start.Margin=new Padding(0,6,8,6);stop.Margin=new Padding(0,6,0,6);start.Click+=(o,e)=>Launch();stop.Click+=(o,e)=>Stop();stop.Enabled=false;actions.Controls.Add(start);actions.Controls.Add(stop);root.Controls.Add(actions,0,2);
 status.Text="Агент не запущен";status.Dock=DockStyle.Fill;status.TextAlign=ContentAlignment.MiddleLeft;status.ForeColor=Muted;root.Controls.Add(status,0,3);
 autoStatus.Dock=DockStyle.Fill;autoStatus.TextAlign=ContentAlignment.MiddleLeft;autoStatus.ForeColor=Muted;root.Controls.Add(autoStatus,0,4);
 root.Controls.Add(new Label{Text="Журнал агента · старые записи не подтверждают текущую связь",ForeColor=Muted,Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft},0,5);
 log.Dock=DockStyle.Fill;log.Multiline=true;log.ReadOnly=true;log.ScrollBars=ScrollBars.Vertical;log.BackColor=Card;log.ForeColor=Ink;log.BorderStyle=BorderStyle.FixedSingle;log.Font=new Font("Consolas",9);root.Controls.Add(log,0,6);
 var title = (System.Reflection.AssemblyTitleAttribute)Attribute.GetCustomAttribute(GetType().Assembly, typeof(System.Reflection.AssemblyTitleAttribute));
 Text = title == null ? "AdminEye" : title.Title;
 heading.Text = Text;
 try{var saved=LoadSettings();if(saved!=null){host.Text=saved.Host;name.Text=saved.Name;token.Text=saved.Token;autoRun.Checked=saved.Auto;}}catch{status.Text="Сохранённые настройки недоступны — введите их заново";}
 refresh.Interval=1000;refresh.Tick+=(o,e)=>RefreshState();refresh.Start();RestoreAgent();UpdateAutoStatus();
 FormClosed+=(o,e)=>{brandImage.Dispose();refresh.Stop();refresh.Dispose();if(agent!=null)agent.Dispose();};
 }
 class DarkButton : Button {
  bool pressed;
  protected override void OnMouseDown(MouseEventArgs e){pressed=true;base.OnMouseDown(e);Invalidate();}
  protected override void OnMouseUp(MouseEventArgs e){pressed=false;base.OnMouseUp(e);Invalidate();}
  protected override void OnMouseLeave(EventArgs e){pressed=false;base.OnMouseLeave(e);Invalidate();}
  protected override void OnPaint(PaintEventArgs e){
   var color=BackColor;
   if(Enabled&&pressed)color=FlatAppearance.MouseDownBackColor;
   else if(Enabled&&ClientRectangle.Contains(PointToClient(Cursor.Position)))color=FlatAppearance.MouseOverBackColor;
   using(var brush=new SolidBrush(color))e.Graphics.FillRectangle(brush,ClientRectangle);
   using(var pen=new Pen(FlatAppearance.BorderColor))e.Graphics.DrawRectangle(pen,0,0,Width-1,Height-1);
   TextRenderer.DrawText(e.Graphics,Text,Font,ClientRectangle,Enabled?ForeColor:Muted,TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter);
   if(Focused&&ShowFocusCues)ControlPaint.DrawFocusRectangle(e.Graphics,new Rectangle(4,4,Width-8,Height-8),Ink,color);
  }
 }
 static void StyleButton(Button button,bool primary){button.FlatStyle=FlatStyle.Flat;button.FlatAppearance.BorderColor=primary?Accent:Color.FromArgb(58,76,100);button.BackColor=primary?Accent:Card;button.ForeColor=primary?Bg:Ink;button.FlatAppearance.MouseOverBackColor=primary?Color.FromArgb(125,185,255):Color.FromArgb(40,56,78);button.FlatAppearance.MouseDownBackColor=Color.FromArgb(64,125,190);button.Cursor=Cursors.Hand;button.MinimumSize=new Size(100,40);button.UseVisualStyleBackColor=false;}
 class Settings{public string Host,Name,Token;public bool Auto;}
 static string FolderKey(){using(var sha=SHA256.Create()){return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(AppDomain.CurrentDomain.BaseDirectory.ToUpperInvariant()+SettingsSuffix))).Replace("-","");}}
 static string SettingsPath(){return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NodeWatch",FolderKey(),"settings.bin");}
 static byte[] EncodeSettings(Settings settings){return ProtectedData.Protect(Encoding.UTF8.GetBytes(settings.Host+"\n"+settings.Name+"\n"+settings.Token+"\n"+(settings.Auto?"1":"0")),null,DataProtectionScope.CurrentUser);}
 static Settings DecodeSettings(byte[] bytes){var fields=Encoding.UTF8.GetString(ProtectedData.Unprotect(bytes,null,DataProtectionScope.CurrentUser)).Split('\n');if(fields.Length!=4)throw new InvalidDataException("Некорректные настройки");return new Settings{Host=fields[0],Name=fields[1],Token=fields[2],Auto=fields[3]=="1"};}
 static Settings LoadSettings(){return File.Exists(SettingsPath())?DecodeSettings(File.ReadAllBytes(SettingsPath())):null;}
 static void SaveSettings(Settings settings){Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath()));File.WriteAllBytes(SettingsPath(),EncodeSettings(settings));}
 static string LegacyAutoValueName(){return "NodeWatch_"+FolderKey().Substring(0,12);}
 static string AutoValueName(){
  var title=(System.Reflection.AssemblyTitleAttribute)Attribute.GetCustomAttribute(typeof(NodeWatchLauncher).Assembly,typeof(System.Reflection.AssemblyTitleAttribute));
  return title==null||String.IsNullOrWhiteSpace(title.Title)?"AdminEye":title.Title;
 }
 static string AutoCommand(){return Quote(Application.ExecutablePath)+" --auto";}
 static void UpdateAutoStartKey(RegistryKey key,RegistryKey owner,bool enable,string displayName,string command,string legacyName){
  string previous=owner.GetValue("RunValueName") as string;
  string previousCommand=owner.GetValue("RunCommand") as string;
  string selected=displayName;
  var existing=key.GetValue(selected) as string;
  if(existing!=null&&existing!=command&&!(selected==previous&&existing==previousCommand))selected=displayName+" ("+legacyName+")";
  if(enable){
   var collision=key.GetValue(selected) as string;
   if(collision!=null&&collision!=command&&!(selected==previous&&collision==previousCommand))throw new InvalidOperationException("Имя записи автозапуска уже занято другой программой.");
   key.SetValue(selected,command);
  }
  if(previous!=null&&(!enable||previous!=selected)&&Equals(key.GetValue(previous),previousCommand))key.DeleteValue(previous,false);
  foreach(string entry in key.GetValueNames()){
   if((!enable||entry!=selected)&&(entry==legacyName||Equals(key.GetValue(entry),command)))key.DeleteValue(entry,false);
  }
  if(enable){owner.SetValue("RunValueName",selected);owner.SetValue("RunCommand",command);}
  else{owner.DeleteValue("RunValueName",false);owner.DeleteValue("RunCommand",false);}
 }
 static void ApplyAutoStart(bool enable){
  using(var key=Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
  using(var owner=Registry.CurrentUser.CreateSubKey(@"Software\NodeWatch\Autostart\"+FolderKey()))
   UpdateAutoStartKey(key,owner,enable,AutoValueName(),AutoCommand(),LegacyAutoValueName());
 }
 internal static void DisableAutoStart(){
  SetRemoteAutoStart(false);
 }
 internal static void EnableAutoStart(){
  SetRemoteAutoStart(true);
 }
 static void SetRemoteAutoStart(bool enable){
  ApplyAutoStart(enable);
  var settings=LoadSettings();
  if(settings!=null&&settings.Auto!=enable){settings.Auto=enable;SaveSettings(settings);}
 }
 void UpdateAutoStatus(){try{
  using(var key=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
  using(var owner=Registry.CurrentUser.OpenSubKey(@"Software\NodeWatch\Autostart\"+FolderKey())){
   string registered=owner==null?null:owner.GetValue("RunValueName") as string;
   bool enabled=key!=null&&(Equals(key.GetValue(LegacyAutoValueName()),AutoCommand())||(registered!=null&&Equals(key.GetValue(registered),AutoCommand()))||Equals(key.GetValue(AutoValueName()),AutoCommand()));
   autoStatus.Text=enabled?"Автозапуск при входе: включён":"Автозапуск при входе: выключен";
  }
 }catch{autoStatus.Text="Не удалось проверить автозапуск";}}

 static string Quote(string s){return "\""+s+"\"";}
 static ProcessStartInfo MakeStartInfo(string host,string name,string token){
 var info = new ProcessStartInfo(Application.ExecutablePath, "--agent-native " + Quote(host) + " " + Quote(name));
 info.EnvironmentVariables["NODEWATCH_TOKEN"] = token;
 info.WorkingDirectory=AppDomain.CurrentDomain.BaseDirectory;info.UseShellExecute=false;info.CreateNoWindow=true;
 info.EnvironmentVariables["NODEWATCH_LOG_FILE"]=LogFile;
 info.EnvironmentVariables["NODEWATCH_STOP_EVENT"]=EventName();
 return info;
 }
 void RestoreAgent(){try{if(!File.Exists(WatchFile)&&!File.Exists(StateFile))return;var parts=File.ReadAllText(File.Exists(WatchFile)?WatchFile:StateFile).Split('|');var p=Process.GetProcessById(int.Parse(parts[0]));if(p.StartTime.ToUniversalTime().Ticks!=long.Parse(parts[1])||p.HasExited)return;agent=p;start.Enabled=false;stop.Enabled=true;}catch{}}
 void RefreshState(){
 if(agent==null)RestoreAgent();
 if(agent!=null){try{var saved=LoadSettings();if(saved!=null&&autoRun.Checked!=saved.Auto){autoRun.Checked=saved.Auto;UpdateAutoStatus();}}catch{}}
 try{if(agent!=null&&agent.HasExited){agent.Dispose();agent=null;start.Enabled=true;stop.Enabled=false;if(File.Exists(WatchFile))File.Delete(WatchFile);}}catch{}
 host.Enabled=name.Enabled=token.Enabled=autoRun.Enabled=agent==null;
 status.ForeColor=agent!=null?Color.FromArgb(100,210,135):Muted;
 status.Text=agent!=null ? (File.Exists(WatchFile) ? "Перезапуск включён · окно можно закрыть" : "Агент без наблюдателя · остановите и подключите заново") : "Агент не запущен · журнал ниже может быть старым";
 try{if(File.Exists(LogFile))using(var stream=new FileStream(LogFile,FileMode.Open,FileAccess.Read,FileShare.ReadWrite)){if(stream.Length>64000)stream.Seek(-64000,SeekOrigin.End);using(var reader=new StreamReader(stream,System.Text.Encoding.UTF8)){log.Text=reader.ReadToEnd();log.SelectionStart=log.TextLength;log.ScrollToCaret();}}}catch{}
 }
 void Write(string s){log.AppendText(s+Environment.NewLine);}

 void Launch(){
 RestoreAgent();if(agent!=null&&!agent.HasExited){MessageBox.Show("Агент уже работает. Для завершения нажмите Остановить.");return;}
 if(String.IsNullOrWhiteSpace(host.Text)||String.IsNullOrWhiteSpace(name.Text)||String.IsNullOrEmpty(token.Text)){MessageBox.Show("Заполните сервер, имя и токен.");return;}
 foreach(string value in new[]{host.Text,name.Text,token.Text}) if(value.IndexOfAny(new[]{'"','\r','\n'})>=0 || value.EndsWith("\\")){MessageBox.Show("Поля не должны содержать кавычки, переводы строк или завершающий обратный слеш.");return;}
 try {
 var settings=new Settings{Host=host.Text.Trim(),Name=name.Text.Trim(),Token=token.Text,Auto=autoRun.Checked};
 SaveSettings(settings);
 var info=new ProcessStartInfo(Application.ExecutablePath,"--run-saved");
 info.UseShellExecute=false;info.CreateNoWindow=true;info.WorkingDirectory=AppDomain.CurrentDomain.BaseDirectory;
 agent=Process.Start(info);start.Enabled=false;stop.Enabled=true;
 ApplyAutoStart(autoRun.Checked);UpdateAutoStatus();

 log.Text="Агент запущен. Окно можно закрыть. Подключение проверяйте по журналу и странице сервера.";

 }catch(Exception ex){MessageBox.Show("Не удалось запустить агент: "+ex.Message);}
 }
 static bool SignalStop(){try{using(var signal=EventWaitHandle.OpenExisting(EventName())){signal.Set();return true;}}catch(WaitHandleCannotBeOpenedException){return false;}}
 void Stop()
 {
     try
     {
         DisableAutoStart();
         autoRun.Checked = false;
     }
     catch (Exception error)
     {
         MessageBox.Show("Не удалось отключить автозапуск: " + error.Message, Text);
     }
     finally
     {
         UpdateAutoStatus();
     }

     try
     {
         if (!SignalStop() && agent != null && !agent.HasExited)
             agent.Kill();
         status.Text = "Остановка агента и перезапуска…";
     }
     catch (Exception error)
     {
         MessageBox.Show("Не удалось остановить агент: " + error.Message, Text);
     }
 }
 static void Watch(string host,string name,string token){
  bool owner;
  using(var mutex=new Mutex(true,EventName()+"_Mutex",out owner)){
   if(!owner)return;
   try{
    using(var signal=new EventWaitHandle(false,EventResetMode.ManualReset,EventName())){
     signal.Reset();
     File.WriteAllText(WatchFile,Process.GetCurrentProcess().Id+"|"+Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks);
     while(!signal.WaitOne(0)){
      Process child=null;
      try{
       var info=MakeStartInfo(host,name,token);
       child=Process.Start(info);
       File.WriteAllText(StateFile,child.Id+"|"+child.StartTime.ToUniversalTime().Ticks);
       while(!signal.WaitOne(500)&&!child.HasExited){}
      }catch(Exception ex){File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,RunFilePrefix+"supervisor.log"),DateTime.Now+" "+ex.GetType().Name+Environment.NewLine);}
      finally{if(child!=null){try{if(!child.HasExited)child.Kill();child.WaitForExit(3000);}catch{}child.Dispose();}try{File.Delete(StateFile);}catch{}}
      if(signal.WaitOne(5000))break;
     }
    }
   }finally{try{File.Delete(WatchFile);}catch{}mutex.ReleaseMutex();}
  }
 }

 [STAThread] public static void Main(string[] args){
 if (args.Length == 3 && args[0] == "--agent-native")
 {
     Environment.ExitCode = NodeWatchAgentNative.Run(new[] { args[1], args[2] });
     return;
 }
 if(args.Length==1&&(args[0]=="--auto"||args[0]=="--run-saved")){try{var settings=LoadSettings();if(settings!=null&&(args[0]!="--auto"||settings.Auto))Watch(settings.Host,settings.Name,settings.Token);}catch(Exception ex){File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,RunFilePrefix+"supervisor.log"),DateTime.Now+" "+ex.GetType().Name+Environment.NewLine);}return;}if(args.Length==1 && args[0]=="--self-test"){if(Quote("a b")!="\"a b\"")Environment.Exit(1);var info=MakeStartInfo("localhost","test","test");if(info.RedirectStandardOutput||info.RedirectStandardError||info.UseShellExecute||!info.CreateNoWindow||info.EnvironmentVariables["NODEWATCH_STOP_EVENT"]!=EventName())Environment.Exit(2);var saved=new Settings{Host="127.0.0.1",Name="Тест ПК",Token="test-token",Auto=true};var bytes=EncodeSettings(saved);var decoded=DecodeSettings(bytes);if(decoded.Host!=saved.Host||decoded.Name!=saved.Name||decoded.Token!=saved.Token||!decoded.Auto)Environment.Exit(3);if(Encoding.UTF8.GetString(bytes).Contains(saved.Token)||!AutoCommand().EndsWith(" --auto"))Environment.Exit(4);return;}Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);Application.Run(new NodeWatchLauncher());}
}
