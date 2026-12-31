using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
namespace TriPressWin {
static class TriPressTests {
 static int count;
 static string TestRoot;
 static void Check(bool ok,string name){if(!ok)throw new Exception(name);count++;Console.WriteLine("PASS "+name);}
 [STAThread] static int Main(){TestRoot=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"test-data",Guid.NewGuid().ToString("N"));Config.DataDirectory=Path.Combine(TestRoot,"TriPress");
 try {
  Check(Api.BuildBody("abc\n\"def").Contains("\\n\\\""),"original memos JSON escaping");Check(Api.Url("https://example.test/openapi/memos","same-id").EndsWith("memoId=same-id"),"original memos stable id contract");
  using(var ui=new SettingsForm(new Config())){Check(ui.Text=="TriPress 小工具 for Win · 设置","restored settings product name");Check(!ui.Controls.OfType<Button>().Any(b=>b.Text.Contains("显式导入")),"legacy import button removed from settings");Check(!ui.Controls.OfType<TabControl>().Any(),"settings no longer expose bridge tab");Check(ui.Controls.OfType<Label>().Any(l=>l.Text.Contains("「刷新标签」")&&l.Text.Contains("memos:read")),"tag refresh permission note lives in settings");}
  System.Threading.SynchronizationContext.SetSynchronizationContext(null);
  TagRegression();
  System.Threading.SynchronizationContext.SetSynchronizationContext(null);
  MemoCreationRegression();
  System.Threading.SynchronizationContext.SetSynchronizationContext(null);
  TasksRegression();
  System.Threading.SynchronizationContext.SetSynchronizationContext(null);
  ConfigurationAndTagSyncRegression();
  Console.WriteLine("TOTAL "+count+" PASS");return 0;
 }catch(Exception ex){Console.WriteLine("FAIL "+ex);return 1;}
 }
 static object Field(object instance,string name){return instance.GetType().GetField(name,System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).GetValue(instance);}
  static void Invoke(object instance,string name,params object[] args){instance.GetType().GetMethod(name,System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).Invoke(instance,args);}
  static void Key(MemoForm form,TextBox input,Keys key){var e=new KeyEventArgs(key);Invoke(form,"OnInputKeyDown",input,e);if(!e.SuppressKeyPress||key==Keys.Up||key==Keys.Down)typeof(TextBox).GetMethod("OnKeyUp",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).Invoke(input,new object[]{new KeyEventArgs(key)});Application.DoEvents();}
  static void TagRegression(){
   using(var http=new System.Net.Http.HttpClient(new FakeTagHandler()))using(var form=new MemoForm(new Config(),http,m=>{},()=>new System.Collections.Generic.List<string>(Enumerable.Range(1,12).Select(i=>"Area/"+i.ToString("00"))).Concat(new[]{"Book/心理学","Other/Area"}).ToList(),new TaskService(new Config(),http),()=>System.Threading.Tasks.Task.FromResult(""))){
    form.Show();Application.DoEvents();var input=(TextBox)Field(form,"_input");var list=(ListBox)Field(form,"_tags");
    input.Text="#A";input.SelectionStart=input.TextLength;Invoke(form,"RefreshTagPopup");Check(list.Visible&&list.Items.Count==13&&list.Items[0].ToString()=="#Area/01"&&list.Items[12].ToString()=="#Other/Area","original tag popup prefix before contains matching");
    Key(form,input,Keys.Down);Key(form,input,Keys.Down);Key(form,input,Keys.Down);Check(list.SelectedIndex==3,"tag Down KeyUp keeps selected row instead of resetting");Invoke(form,"RefreshTagPopup");Check(list.SelectedIndex==3,"same tag fragment rebuild preserves selected row");Key(form,input,Keys.Up);Check(list.SelectedIndex==2,"tag Up keeps selected row");Key(form,input,Keys.Enter);Check(input.Text=="#Area/03 "&&!list.Visible,"tag Enter accepts selection and appends space");
    input.Text="#Are";input.SelectionStart=input.TextLength;Invoke(form,"RefreshTagPopup");Check(list.SelectedIndex==0,"changed tag fragment resets selection");Key(form,input,Keys.Up);Check(list.SelectedIndex==12&&list.TopIndex>0,"tag wrap selection scrolls into view");Key(form,input,Keys.Tab);Check(input.Text=="#Other/Area "&&!list.Visible,"tag Tab accepts contains match");
    input.Text="#A";input.SelectionStart=input.TextLength;Invoke(form,"RefreshTagPopup");Key(form,input,Keys.Escape);Check(form.Visible&&!list.Visible,"tag Escape closes popup without hiding editor");Key(form,input,Keys.Escape);Check(!form.Visible,"second Escape retains original hide behavior");
    form.Show();input.Text="#心理";input.SelectionStart=input.TextLength;Invoke(form,"RefreshTagPopup");Check(list.Visible&&list.Items.Count==1,"Unicode substring tag matching retained");Invoke(form,"OnTagListMouseDown",list,new MouseEventArgs(MouseButtons.Left,1,3,3,0));Check(input.Text=="#Book/心理学 ","tag mouse selection accepts original item");
    input.Text="draft survives";form.Hide();form.Show();Check(input.Text=="draft survives","memo draft survives hide and reopen");Check(form.Text=="TriPress 小工具 for Win · 记录","restored editor product name");form.Hide();
   }
  }
  static void SendMemo(MemoForm form){Invoke(form,"Send");var deadline=DateTime.UtcNow.AddSeconds(5);while((bool)Field(form,"_busy")&&DateTime.UtcNow<deadline){Application.DoEvents();Thread.Yield();}if((bool)Field(form,"_busy"))throw new TimeoutException("mock memo request did not finish on UI thread");}
   static void MemoCreationRegression(){
   var handler=new FakeTagHandler{Payload="{}",Code=System.Net.HttpStatusCode.ServiceUnavailable};int notices=0;
   var memoCfg=new Config{Pat="memos_pat_FAKE",Endpoint="https://example.test/openapi/memos"};
   using(var client=new System.Net.Http.HttpClient(handler))using(var form=new MemoForm(memoCfg,client,m=>notices++,()=>new System.Collections.Generic.List<string>(),new TaskService(memoCfg,client),()=>System.Threading.Tasks.Task.FromResult(""))){
    form.Show();Application.DoEvents();SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());var input=(TextBox)Field(form,"_input");input.Text="private #Area/01\n\"note\"";SendMemo(form);Application.DoEvents();string first=handler.RequestUrl;
    Check(input.TextLength>0&&Field(form,"_memoId")!=null,"memo failed save preserves draft and stable ID");SendMemo(form);Application.DoEvents();Check(handler.RequestUrl==first,"memo same-content retry reuses exact memoId URL");input.AppendText(" changed");SendMemo(form);Application.DoEvents();Check(handler.RequestUrl!=first,"memo changed draft generates a new memoId");
    Check(handler.RequestBody.Contains("\"content_type\":\"markdown\"")&&handler.RequestBody.Contains("\\n\\\"note\\\""),"memo request retains Markdown and escaped text contract");handler.Code=System.Net.HttpStatusCode.Created;SendMemo(form);Application.DoEvents();Check(input.TextLength==0&&Field(form,"_memoId")==null&&notices==1,"memo confirmed creation clears draft and notifies");form.Hide();
   }
  }
  sealed class FakeTagHandler:System.Net.Http.HttpMessageHandler{
   internal string Payload,RequestUrl,RequestBody;internal System.Net.HttpStatusCode Code=System.Net.HttpStatusCode.OK;internal int Requests;
   protected override async System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request,CancellationToken ct){Requests++;RequestUrl=request.RequestUri.ToString();RequestBody=request.Content==null?"":await request.Content.ReadAsStringAsync();return new System.Net.Http.HttpResponseMessage(Code){Content=new System.Net.Http.StringContent(Payload??"",System.Text.Encoding.UTF8,"application/json")};}
  }
  static void TasksRegression(){
   string url=TasksApi.Url("https://example.test/openapi/memos","today");
   Check(url.StartsWith("https://example.test/openapi/tasks?view=today&limit=100&tz="),"tasks endpoint and view query");
   Check(Api.Url("https://example.test/openapi/memos","id")=="https://example.test/openapi/memos?memoId=id","memo endpoint unchanged next to tasks");
   string payload="{\"tasks\":["+
    "{\"uid\":\"a\",\"title\":\"写周报\",\"status\":\"OPEN\",\"priority\":5,\"time_mode\":\"ALL_DAY\",\"due_date\":\"2026-12-30\",\"tags\":[\"工作\",\"Proj/X\"]},"+
    "{\"uid\":\"b\",\"title\":\"已完成项\",\"status\":\"DONE\",\"priority\":0,\"time_mode\":\"NONE\",\"tags\":[]},"+
    "{\"uid\":\"c\",\"title\":\"进行中项\",\"status\":\"IN_PROGRESS\",\"priority\":0,\"time_mode\":\"FLOATING\",\"due_local\":\"2026-12-30T09:00\",\"tags\":[]},"+
    "{\"uid\":\"d\",\"title\":\"逾期项\",\"status\":\"OPEN\",\"priority\":1,\"time_mode\":\"ALL_DAY\",\"due_date\":\"2026-12-29\",\"tags\":[]},"+
    "{\"uid\":\"e\",\"title\":\"已删除\",\"status\":\"OPEN\",\"priority\":0,\"time_mode\":\"NONE\",\"tags\":[],\"deleted_ts\":1}"+
   "],\"nextCursor\":null}";
   var now=new DateTime(2026,12,30,12,0,0);
   var cards=TasksApi.FormatTasks(payload,now);
   Check(cards.Count==3&&cards[0].Uid=="d"&&cards[1].Uid=="a"&&cards[2].Uid=="c","tasks sorted by due time with overdue and earlier deadline first");
   Check(TasksApi.FormatTasks("{\"tasks\":[{\"uid\":\"later\",\"title\":\"later\",\"status\":\"OPEN\",\"time_mode\":\"FLOATING\",\"due_local\":\"2026-12-30T15:00\"},{\"uid\":\"none\",\"title\":\"none\",\"status\":\"OPEN\",\"time_mode\":\"NONE\"},{\"uid\":\"early\",\"title\":\"early\",\"status\":\"OPEN\",\"time_mode\":\"ALL_DAY\",\"due_date\":\"2026-12-29\"}]}",now).Select(c=>c.Uid).SequenceEqual(new[]{"early","later","none"}),"undated tasks sort after dated tasks");
   var cardA=cards.Single(c=>c.Uid=="a");var cardC=cards.Single(c=>c.Uid=="c");var cardD=cards.Single(c=>c.Uid=="d");
   Check(cardA.Title=="写周报"&&cardA.PriorityLabel=="高优先级"&&cardA.DueText=="今天"&&cardA.TagsText=="#工作 #Proj/X"&&!cardA.Overdue,"task card has title, priority, due and tags for three-line layout");
   Check(cardC.InProgress&&cardC.Body.StartsWith("▶ ")&&cardC.Overdue&&cardC.DueText=="逾期 09:00"&&cardC.PriorityLabel=="无优先级","task card marks in-progress and overdue time");
   Check(cardD.PriorityLabel=="低优先级"&&cardD.Overdue&&cardD.DueText=="逾期 12/29","task card marks overdue all-day task");
   Check(TasksApi.ViewKeys.Length==5&&TasksApi.ViewLabels.SequenceEqual(new[]{"最近7天","今天","明天","收集箱","全部任务"}),"five task tabs keep requested order and labels");
   Check(cardA.Uid=="a"&&TasksApi.TaskUrl("https://example.test/openapi/memos","uid-1")=="https://example.test/tasks/uid-1"&&TasksApi.TasksUrl("https://example.test/openapi/memos")=="https://example.test/tasks","task keeps uid and builds web detail and list links");
   Check(new Config().Endpoint=="","no hardcoded default endpoint; endpoint comes from settings");
   var due=TasksApi.CollectDue(payload,now,k=>false);
   Check(due.Count==3&&due.Exists(c=>c.Uid=="a")&&due.Exists(c=>c.Uid=="c")&&due.Exists(c=>c.Uid=="d"),"due tasks collected at planned date/time and skip done/deleted");
   Check(TasksApi.CollectDue("{\"tasks\":[{\"uid\":\"f\",\"title\":\"未来\",\"status\":\"OPEN\",\"time_mode\":\"FLOATING\",\"due_local\":\"2026-12-30T13:00\"}]}",now,k=>false).Count==0,"future task is not notified early");
   var store=new TaskAlertStore(Path.Combine(TestRoot,"task-notified.txt"));
   foreach(var card in due) store.Add(card.AlertKey);
   var reloaded=new TaskAlertStore(Path.Combine(TestRoot,"task-notified.txt"));
   Check(reloaded.Contains("a|ALL_DAY|2026-12-30")&&TasksApi.CollectDue(payload,now,reloaded.Contains).Count==0,"due notification dedup persisted across restart");
   var cfg=new Config{Pat="memos_pat_FAKE",Endpoint="https://example.test/openapi/memos"};
   var handler=new FakeTagHandler{Payload=payload};
   using(var client=new System.Net.Http.HttpClient(handler)){
    var service=new TaskService(cfg,client);
    Check(TaskService.RefreshInterval==TimeSpan.FromMinutes(10),"task cache refresh interval is ten minutes");
    using(var form=new MemoForm(cfg,client,m=>{},()=>new System.Collections.Generic.List<string>(),service,()=>System.Threading.Tasks.Task.FromResult(""))){
     form.Show();Application.DoEvents();
     var tabs=(TabControl)Field(form,"_tasksTabs");
     var input=(TextBox)Field(form,"_input");
     var refreshButton=Field(form,"_refreshButton") as Button;
     Check(tabs.TabPages.Count==5&&tabs.TabPages[0].Text=="最近7天"&&tabs.TabPages[4].Text=="全部任务","task tabs rendered above memo input");
     Check(refreshButton!=null&&refreshButton.Text=="刷新"&&tabs.Width==form.ClientSize.Width-20&&refreshButton.Right==tabs.Right&&refreshButton.Top>=tabs.Top&&refreshButton.Bottom<=tabs.Top+34,"refresh button overlays far right of tab header without taking a column");
     Check(tabs.Bottom<=input.Top,"task tabs positioned above memo input");
     Check(tabs.SelectedIndex==1,"today tab selected by default");
     SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
     Invoke(form,"RefreshTasks","today");
     var lists=(System.Collections.Generic.Dictionary<string,ListBox>)Field(form,"_taskLists");
     var todayList=lists["today"];
     for(int i=0;i<50&&(todayList.Items.Count==0||todayList.Items[0].ToString()=="正在加载任务…");i++){Application.DoEvents();Thread.Sleep(20);}
     var rendered=todayList.Items.Count==3?todayList.Items[0] as TaskCard:null;
     var renderedA=todayList.Items.Count==3?todayList.Items.Cast<TaskCard>().SingleOrDefault(c=>c.Uid=="a"):null;
     Check(rendered!=null&&rendered.Uid=="d","task panel shows earliest overdue task first");
     Check(renderedA!=null&&renderedA.Title=="写周报"&&renderedA.Content==""&&renderedA.PriorityLabel=="高优先级"&&renderedA.TagsText=="#工作 #Proj/X","task panel renders fetched current tasks as cards");
     Check(todayList.DrawMode==DrawMode.OwnerDrawVariable,"task cards use owner-drawn three-line layout");
     Check(handler.Requests==1&&handler.RequestUrl.StartsWith("https://example.test/openapi/tasks?view=today"),"task panel calls openapi tasks endpoint");
     int before=handler.Requests;
     Invoke(form,"RefreshTasks","today");Application.DoEvents();
     Check(handler.Requests==before&&!service.IsStale("today"),"fresh task cache skips server before ten minutes");
     var cached=new TaskService(cfg,client);
     Check(cached.GetCards("today")!=null&&cached.GetCards("today").Count==3&&!cached.IsStale("today"),"task cache persisted locally and reloaded");
     tabs.SelectedIndex=0;Application.DoEvents();
     for(int i=0;i<50&&service.GetCards("next7days")==null;i++){Application.DoEvents();Thread.Sleep(20);}
     Check(service.GetCards("next7days")!=null,"switching tab fetches and caches that view");
     using(var form2=new MemoForm(cfg,client,m=>{},()=>new System.Collections.Generic.List<string>(),service,()=>System.Threading.Tasks.Task.FromResult(""))){
      var tabs2=(TabControl)Field(form2,"_tasksTabs");
      Check(tabs2.SelectedIndex==0,"selected task tab remembered locally across reopen");
     }
     form.Hide();
    }
    var icon=Icons.Create();
    Check(icon!=null&&typeof(Icons).Assembly.GetManifestResourceStream(Icons.LogoResource)!=null,"Tri-Index color logo embedded for app and tray icon");
    if(icon!=null)icon.Dispose();
   }
  }
  static void ConfigurationAndTagSyncRegression(){
   var cfg=new Config{Pat="memos_pat_FAKE_FOR_TEST_ONLY",Endpoint="https://example.test/openapi/memos"};cfg.Save();Check(Config.Load().Pat==cfg.Pat,"TriPress DPAPI configuration round trip isolated from production");TagStore.Save(new[]{"Area/01","Book/心理学"});Check(TagStore.Load().Count==2,"TriPress local tag cache preserved");
   var handler=new FakeTagHandler{Payload="{\"result\":{\"structuredContent\":{\"tags\":[{\"tag\":\"Area\",\"children\":[{\"tag\":\"Area/01\"}]},{\"tag\":\"Area/01\"}]}}}"};using(var client=new System.Net.Http.HttpClient(handler)){var tags=TagSync.FetchAsync(client,"https://example.test/openapi/memos","FAKE").GetAwaiter().GetResult();Check(tags.Tags.SequenceEqual(new[]{"Area","Area/01"}),"original MCP tag_tree hierarchy flattened and deduplicated");Check(handler.RequestUrl=="https://example.test/openapi/mcp"&&handler.RequestBody.Contains("tag_tree"),"original MCP tag sync request retained");handler.Code=System.Net.HttpStatusCode.Forbidden;var denied=TagSync.FetchAsync(client,"https://example.test/openapi/memos","FAKE").GetAwaiter().GetResult();Check(denied.PermissionDenied&&TagStore.Load().Count==2,"tag read permission error retains local cached tags");}
  }
}}
