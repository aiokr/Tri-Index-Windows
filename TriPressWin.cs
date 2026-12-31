// Memos 托盘：常驻 Windows 托盘，点击输入正文后按 OpenAPI 契约 POST 一条私有笔记到 Tri-Index。
// 无第三方依赖、WinForms + HttpClient，编译目标为 Windows 自带的 .NET Framework 4.8。
// Memos 创建契约：POST /openapi/memos?memoId=<uuid>，body {content, content_type}。
// 标签补全通过 MCP /openapi/mcp 的 tag_tree 工具拉取，只有 PAT 带 memos:read 权限时可用。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TriPressWin
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            bool created;
            using (var mutex = new Mutex(true, @"Local\TriPressWin.SingleInstance", out created))
            {
                if (!created)
                {
                    // 已有实例：提示图标位置（Windows 11 新图标默认进「隐藏的图标」区）
                    MessageBox.Show(
                        "TriPress 小工具 for Win 已在运行。\r\n\r\n如果任务栏上看不到图标，请点击任务栏右下角的 ^ 展开隐藏图标，" +
                        "\r\n或在“设置 → 个性化 → 任务栏 → 其他系统托盘图标”里打开 TriPress 小工具 for Win。",
                        "TriPress 小工具 for Win", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }
                try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }
                catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Native.SetProcessDPIAware();
                Application.Run(new TrayApp());
            }
            return 0;
        }
    }

    static class Native
    {
        [DllImport("user32.dll")] internal static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] internal static extern bool DestroyIcon(IntPtr handle);
    }

    // 配置：%APPDATA%\TriPress\config.txt；PAT 用 DPAPI（当前用户）加密后 base64 保存。
    sealed class Config
    {
        internal string Pat = "";
        internal string Endpoint = "";

        internal static string DataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TriPress");
        internal static string DirPath { get { return DataDirectory; } }

        static string FilePath { get { return Path.Combine(DirPath, "config.txt"); } }

        internal static Config Load()
        {
            var config = new Config();
            try
            {
                if (!File.Exists(FilePath)) return config;
                foreach (var line in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    int split = line.IndexOf('=');
                    if (split <= 0) continue;
                    string key = line.Substring(0, split).Trim();
                    string value = line.Substring(split + 1).Trim();
                    if (key == "pat") config.Pat = Unprotect(value);
                    else if (key == "endpoint" && value.Length > 0) config.Endpoint = value;
                }
            }
            catch { }
            return config;
        }

        internal void Save()
        {
            Directory.CreateDirectory(DirPath);
            var text = new StringBuilder();
            text.AppendLine("# TriPress 小工具 for Win 配置。pat 已用当前 Windows 账户加密（DPAPI），不要分享此文件。");
            text.AppendLine("pat=" + Protect(Pat));
            text.AppendLine("endpoint=" + Endpoint);
            string temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            byte[] bytes = new UTF8Encoding(false).GetBytes(text.ToString());
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { file.Write(bytes, 0, bytes.Length); file.Flush(true); }
            if (File.Exists(FilePath)) File.Replace(temp, FilePath, null); else File.Move(temp, FilePath);
        }

        static string Protect(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            byte[] cipher = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(cipher);
        }

        static string Unprotect(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            try
            {
                byte[] plain = ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(plain);
            }
            catch { return ""; }
        }
    }

    // 标签缓存：%APPDATA%\TriPress\tags.txt，每行一个标签，便于离线/重启后立刻补全。
    sealed class TagStore
    {
        static string FilePath { get { return Path.Combine(Config.DirPath, "tags.txt"); } }

        internal static List<string> Load()
        {
            var tags = new List<string>();
            try
            {
                if (!File.Exists(FilePath)) return tags;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    string tag = line.Trim();
                    if (tag.Length == 0 || tag.Length > 1000 || !seen.Add(tag)) continue;
                    tags.Add(tag);
                }
            }
            catch { }
            return tags;
        }

        internal static void Save(IList<string> tags)
        {
            try
            {
                Directory.CreateDirectory(Config.DirPath);
                File.WriteAllLines(FilePath, new List<string>(tags), new UTF8Encoding(false));
            }
            catch { }
        }
    }

    // 极简 JSON 解析：只覆盖 MCP 响应需要的对象、数组、字符串、数字、布尔和 null。
    static class Json
    {
        internal static object Parse(string text)
        {
            int index = 0;
            object value = ParseValue(text, ref index);
            SkipSpace(text, ref index);
            if (index < text.Length) throw new FormatException("JSON 尾部有多余内容");
            return value;
        }

        internal static Dictionary<string, object> AsObject(object value)
        {
            return value as Dictionary<string, object>;
        }

        internal static List<object> AsArray(object value)
        {
            return value as List<object>;
        }

        // 按路径逐层取值，任意一层缺失或类型不符都返回 null。
        internal static object Get(object value, params string[] path)
        {
            object current = value;
            foreach (var key in path)
            {
                var node = current as Dictionary<string, object>;
                if (node == null || !node.TryGetValue(key, out current)) return null;
            }
            return current;
        }

        static void SkipSpace(string text, ref int index)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
        }

        static object ParseValue(string text, ref int index)
        {
            SkipSpace(text, ref index);
            if (index >= text.Length) throw new FormatException("JSON 意外结束");
            char c = text[index];
            if (c == '{') return ParseObject(text, ref index);
            if (c == '[') return ParseArray(text, ref index);
            if (c == '"') return ParseString(text, ref index);
            if (c == 't') { Expect(text, ref index, "true"); return true; }
            if (c == 'f') { Expect(text, ref index, "false"); return false; }
            if (c == 'n') { Expect(text, ref index, "null"); return null; }
            return ParseNumber(text, ref index);
        }

        static void Expect(string text, ref int index, string literal)
        {
            if (index + literal.Length > text.Length || string.CompareOrdinal(text, index, literal, 0, literal.Length) != 0)
                throw new FormatException("JSON 字面量无效");
            index += literal.Length;
        }

        static Dictionary<string, object> ParseObject(string text, ref int index)
        {
            var node = new Dictionary<string, object>();
            index++; // {
            SkipSpace(text, ref index);
            if (index < text.Length && text[index] == '}') { index++; return node; }
            while (true)
            {
                SkipSpace(text, ref index);
                if (index >= text.Length || text[index] != '"') throw new FormatException("JSON 对象键无效");
                string key = ParseString(text, ref index);
                SkipSpace(text, ref index);
                if (index >= text.Length || text[index] != ':') throw new FormatException("JSON 对象缺少冒号");
                index++;
                node[key] = ParseValue(text, ref index);
                SkipSpace(text, ref index);
                if (index >= text.Length) throw new FormatException("JSON 对象未结束");
                if (text[index] == ',') { index++; continue; }
                if (text[index] == '}') { index++; return node; }
                throw new FormatException("JSON 对象分隔符无效");
            }
        }

        static List<object> ParseArray(string text, ref int index)
        {
            var node = new List<object>();
            index++; // [
            SkipSpace(text, ref index);
            if (index < text.Length && text[index] == ']') { index++; return node; }
            while (true)
            {
                node.Add(ParseValue(text, ref index));
                SkipSpace(text, ref index);
                if (index >= text.Length) throw new FormatException("JSON 数组未结束");
                if (text[index] == ',') { index++; continue; }
                if (text[index] == ']') { index++; return node; }
                throw new FormatException("JSON 数组分隔符无效");
            }
        }

        static string ParseString(string text, ref int index)
        {
            index++; // 开头的引号
            var text2 = new StringBuilder();
            while (index < text.Length)
            {
                char c = text[index++];
                if (c == '"') return text2.ToString();
                if (c != '\\') { text2.Append(c); continue; }
                if (index >= text.Length) break;
                char escape = text[index++];
                switch (escape)
                {
                    case '"': text2.Append('"'); break;
                    case '\\': text2.Append('\\'); break;
                    case '/': text2.Append('/'); break;
                    case 'b': text2.Append('\b'); break;
                    case 'f': text2.Append('\f'); break;
                    case 'n': text2.Append('\n'); break;
                    case 'r': text2.Append('\r'); break;
                    case 't': text2.Append('\t'); break;
                    case 'u':
                        if (index + 4 > text.Length) throw new FormatException("JSON Unicode 转义不完整");
                        text2.Append((char)int.Parse(text.Substring(index, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        index += 4;
                        break;
                    default: throw new FormatException("JSON 转义字符无效");
                }
            }
            throw new FormatException("JSON 字符串未结束");
        }

        static object ParseNumber(string text, ref int index)
        {
            int start = index;
            while (index < text.Length && "-+.eE0123456789".IndexOf(text[index]) >= 0) index++;
            string literal = text.Substring(start, index - start);
            double number;
            if (!double.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
                throw new FormatException("JSON 数字无效");
            return number;
        }
    }

    // 请求体与响应解析按 OpenAPI / MCP 契约实现；不引入 JSON 库。
    static class Api
    {
        internal static string JsonString(string value)
        {
            var text = new StringBuilder(value.Length + 16);
            text.Append('"');
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '"': text.Append("\\\""); break;
                    case '\\': text.Append("\\\\"); break;
                    case '\n': text.Append("\\n"); break;
                    case '\r': text.Append("\\r"); break;
                    case '\t': text.Append("\\t"); break;
                    default:
                        if (c < ' ') text.Append("\\u").Append(((int)c).ToString("x4"));
                        else text.Append(c);
                        break;
                }
            }
            text.Append('"');
            return text.ToString();
        }

        internal static string BuildBody(string content)
        {
            return "{\"content\":" + JsonString(content) + ",\"content_type\":\"markdown\"}";
        }

        internal static string Url(string endpoint, string memoId)
        {
            return endpoint + (endpoint.IndexOf('?') >= 0 ? "&" : "?") + "memoId=" + memoId;
        }

        // /openapi/memos → /openapi/mcp；其他自定义地址按最后一段替换。
        internal static string McpUrl(string endpoint)
        {
            string trimmed = endpoint.TrimEnd('/');
            int slash = trimmed.LastIndexOf('/');
            return slash > 0 ? trimmed.Substring(0, slash) + "/mcp" : trimmed + "/mcp";
        }

        // 错误 envelope：{"error":{"message":"...","code":"..."}}，只取 message 给人看。
        internal static string ErrorHint(string body)
        {
            if (string.IsNullOrEmpty(body)) return "";
            int key = body.IndexOf("\"message\"", StringComparison.OrdinalIgnoreCase);
            if (key < 0) return "";
            int start = body.IndexOf('"', body.IndexOf(':', key) + 1);
            if (start < 0) return "";
            int end = body.IndexOf('"', start + 1);
            if (end <= start + 1) return "";
            string message = body.Substring(start + 1, end - start - 1);
            return message.Length > 0 && message.Length <= 80 ? "（" + message + "）" : "";
        }
    }

    sealed class TagFetchResult
    {
        internal List<string> Tags = new List<string>();
        internal string Error;
        internal bool PermissionDenied;
    }

    // 通过 MCP（无状态 Streamable HTTP）调用 tag_tree，一次请求拿到全部可读标签。
    static class TagSync
    {
        const string RequestBody = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"tag_tree\",\"arguments\":{\"limit\":1000}}}";

        internal static async Task<TagFetchResult> FetchAsync(HttpClient http, string endpoint, string pat)
        {
            var result = new TagFetchResult();
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Post, Api.McpUrl(endpoint)))
                {
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + pat);
                    request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
                    request.Content = new StringContent(RequestBody, Encoding.UTF8, "application/json");
                    using (var response = await http.SendAsync(request))
                    {
                        string payload = await response.Content.ReadAsStringAsync();
                        int code = (int)response.StatusCode;
                        if (code == 401) { result.Error = "API Key 无效或已撤销，请在设置中更新"; return result; }
                        if (code == 403) { result.Error = "API Key 缺少读取权限（memos:read）"; result.PermissionDenied = true; return result; }
                        if (code == 429) { result.Error = "触发限流（每 Key 10 次/60 秒），请稍后重试"; return result; }
                        if (code != 200) { result.Error = "拉取标签失败：HTTP " + code + Api.ErrorHint(payload); return result; }

                        object root = Json.Parse(payload);
                        if (Json.Get(root, "error") != null)
                        {
                            result.Error = "拉取标签失败" + Hint(Json.Get(root, "error"));
                            return result;
                        }
                        object rpcResult = Json.Get(root, "result");
                        if (rpcResult == null) { result.Error = "标签响应格式异常"; return result; }
                        object isError = Json.Get(rpcResult, "isError");
                        if (isError is bool && (bool)isError)
                        {
                            // 工具层拒绝基本都是权限不足，给出明确提示。
                            result.PermissionDenied = true;
                            result.Error = "API Key 缺少读取权限（memos:read）" + Hint(ParseToolError(rpcResult));
                            return result;
                        }
                        object nodes = Json.Get(rpcResult, "structuredContent", "tags");
                        if (nodes == null) nodes = Json.Get(ParseToolText(rpcResult), "tags");
                        var array = Json.AsArray(nodes);
                        if (array == null) { result.Error = "标签数据格式异常"; return result; }

                        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        Flatten(array, seen, result.Tags, 0);
                        result.Tags.Sort(StringComparer.OrdinalIgnoreCase);
                    }
                }
            }
            catch (Exception error)
            {
                Exception root = error.GetBaseException();
                result.Error = "网络异常，标签未更新：" + (root != null ? root.Message : error.Message);
            }
            return result;
        }

        static void Flatten(List<object> nodes, HashSet<string> seen, List<string> output, int depth)
        {
            if (nodes == null || depth > 32) return;
            foreach (var node in nodes)
            {
                var tag = Json.Get(node, "tag") as string;
                if (!string.IsNullOrEmpty(tag) && seen.Add(tag)) output.Add(tag);
                Flatten(Json.AsArray(Json.Get(node, "children")), seen, output, depth + 1);
            }
        }

        // 工具错误时 content[0].text 是 {"error":{"status":403,"message":"..."}}。
        static object ParseToolError(object rpcResult)
        {
            return Json.Get(ParseToolText(rpcResult), "error");
        }

        // toolResult 的 structuredContent 之外还有 content[0].text（JSON 字符串）。
        static object ParseToolText(object rpcResult)
        {
            var content = Json.AsArray(Json.Get(rpcResult, "content"));
            if (content == null || content.Count == 0) return null;
            var text = Json.Get(content[0], "text") as string;
            if (string.IsNullOrEmpty(text)) return null;
            try { return Json.Parse(text); }
            catch { return null; }
        }

        static string Hint(object error)
        {
            var message = Json.Get(error, "message") as string;
            if (string.IsNullOrEmpty(message) || message.Length > 120) return "";
            return "（" + message + "）";
        }
    }

    static class Icons
    {
        internal const string LogoResource = "TriPressWin.TriIndex.ico";

        internal static Icon Create()
        {
            try
            {
                using (var stream = typeof(Icons).Assembly.GetManifestResourceStream(LogoResource))
                {
                    if (stream != null) return new Icon(stream, SystemInformation.SmallIconSize);
                }
            }
            catch { }
            using (var bitmap = new Bitmap(32, 32))
            {
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    graphics.Clear(Color.Transparent);
                    using (var brush = new SolidBrush(ColorTranslator.FromHtml("#71afdd")))
                        graphics.FillEllipse(brush, 1, 1, 30, 30);
                    using (var font = new Font("Microsoft YaHei", 17f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var text = new SolidBrush(Color.White))
                    using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        graphics.DrawString("记", font, text, new RectangleF(0, 0, 32, 32), format);
                }
                IntPtr handle = bitmap.GetHicon();
                try { return (Icon)Icon.FromHandle(handle).Clone(); }
                finally { Native.DestroyIcon(handle); }
            }
        }
    }

    static class AutoStart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "TriPressWin";
        const string LegacyValueName = "MemoTray";

        internal static bool IsEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                    return key != null && (key.GetValue(ValueName) != null || key.GetValue(LegacyValueName) != null);
            }
            catch { return false; }
        }

        internal static void Set(bool enabled)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (key == null) return;
                    if (enabled) key.SetValue(ValueName, "\"" + Application.ExecutablePath + "\"");
                    else { key.DeleteValue(ValueName, false); key.DeleteValue(LegacyValueName, false); }
                    if (key.GetValue(LegacyValueName) != null) key.DeleteValue(LegacyValueName, false);
                }
            }
            catch { }
        }
    }

    sealed class TrayApp : ApplicationContext
    {
        readonly NotifyIcon _icon;
        readonly Config _config;
        readonly HttpClient _http;
        readonly List<string> _tags;
        readonly TaskAlertStore _taskAlerts;
        readonly TaskService _taskService;
        readonly System.Windows.Forms.Timer _taskAlertTimer;
        readonly System.Windows.Forms.Timer _taskRefreshTimer;
        bool _tagDeniedNotified;
        string _notificationUrl = "";
        MemoForm _memo;
        SettingsForm _settings;

        internal TrayApp()
        {
            _config = Config.Load();
            _tags = TagStore.Load();
            _taskAlerts = new TaskAlertStore(Path.Combine(Config.DirPath, "task-notified.txt"));
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            _taskService = new TaskService(_config, _http);
            _taskService.Updated += delegate(string view) { if (view == "today") CheckTaskAlerts(); };
            _icon = new NotifyIcon();
            _icon.Icon = Icons.Create();
            _icon.Text = "TriPress 小工具 for Win";

            var menu = new ContextMenuStrip();
            menu.Items.Add("记录…", null, delegate { ShowMemo(false); });
            menu.Items.Add("填入剪贴板内容", null, delegate { ShowMemo(true); });
            menu.Items.Add("刷新标签", null, delegate { RefreshTags(false); });
            menu.Items.Add("刷新任务", null, delegate { RefreshTasksFromMenu(); });
            menu.Items.Add("打开 Index", null, delegate { OpenIndexSite(); });
            menu.Items.Add(new ToolStripSeparator());
            var autoStart = new ToolStripMenuItem("开机启动");
            autoStart.Checked = AutoStart.IsEnabled();
            autoStart.Click += delegate
            {
                bool enabled = !autoStart.Checked;
                AutoStart.Set(enabled);
                autoStart.Checked = enabled;
            };
            menu.Items.Add(autoStart);
            menu.Items.Add("在任务栏显示图标…", null, delegate { OpenTraySettings(); });
            menu.Items.Add("设置…", null, delegate { ShowSettings(); });
            menu.Items.Add("退出", null, delegate { ExitApp(); });

            _icon.ContextMenuStrip = menu;
            _icon.MouseClick += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                if (_memo != null && _memo.Visible) _memo.Hide();
                else ShowMemo(false);
            };
            _icon.BalloonTipClicked += delegate { OpenWeb(_notificationUrl); };
            _icon.Visible = true;

            _taskAlertTimer = new System.Windows.Forms.Timer { Interval = 30000 };
            _taskAlertTimer.Tick += delegate { CheckTaskAlerts(); };
            _taskAlertTimer.Start();
            _taskRefreshTimer = new System.Windows.Forms.Timer { Interval = 600000 };
            _taskRefreshTimer.Tick += async delegate
            {
                try { await _taskService.RefreshAllAsync(true); } catch { }
                CheckTaskAlerts();
            };
            _taskRefreshTimer.Start();

            if (string.IsNullOrEmpty(_config.Pat)) ShowSettings();
            else Application.Idle += OnFirstIdle;
        }

        // 启动完成后在 UI 线程拉一次标签，失败静默（保留上次缓存）。
        void OnFirstIdle(object sender, EventArgs e)
        {
            Application.Idle -= OnFirstIdle;
            RefreshTags(true);
            CheckTaskAlerts();
            RefreshTasksOnStartup();
        }

        async void RefreshTasksOnStartup()
        {
            try { await _taskService.RefreshAllStaleAsync(); } catch { }
            CheckTaskAlerts();
        }

        // 每 30 秒只检查本地任务缓存，到期任务弹出 Windows 通知并按计划时间持久去重。
        void CheckTaskAlerts()
        {
            if (string.IsNullOrEmpty(_config.Pat)) return;
            List<TaskCard> cards = _taskService.GetCards("today");
            if (cards == null) return;
            List<TaskCard> due;
            try { due = TasksApi.CollectDueCards(cards, DateTime.Now, _taskAlerts.Contains); }
            catch { return; }
            if (due.Count == 0) return;
            var titles = new List<string>();
            int limit = Math.Min(3, due.Count);
            for (int i = 0; i < limit; i++) titles.Add(due[i].Title);
            string message = due.Count == 1
                ? "「" + due[0].Title + "」已到期" + (due[0].DueText.Length > 0 ? "（" + due[0].DueText + "）" : "")
                : due.Count + " 个任务已到期：" + string.Join("、", titles.ToArray()) + (due.Count > limit ? " 等" : "");
            NotifyDueTask(message, due.Count == 1 ? TasksApi.TaskUrl(_config.Endpoint, due[0].Uid) : TasksApi.TasksUrl(_config.Endpoint));
            foreach (TaskCard card in due) _taskAlerts.Add(card.AlertKey);
        }

        void ShowMemo(bool paste)
        {
            if (string.IsNullOrEmpty(_config.Pat))
            {
                ShowSettings();
                if (string.IsNullOrEmpty(_config.Pat)) return;
            }
            if (_memo == null || _memo.IsDisposed) _memo = new MemoForm(_config, _http, Notify, GetTags, _taskService, RefreshTagsFromPopupAsync);
            if (paste) _memo.FillFromClipboard();
            _memo.ShowPopup();
        }

        List<string> GetTags()
        {
            return _tags;
        }

        void ShowSettings()
        {
            if (_settings == null || _settings.IsDisposed) _settings = new SettingsForm(_config);
            _settings.ShowDialog(); // 保存与校验由 SettingsForm 完成
            if (!string.IsNullOrEmpty(_config.Pat)) RefreshTags(true);
        }

        async Task<TagFetchResult> FetchTagsCoreAsync()
        {
            TagFetchResult result = await TagSync.FetchAsync(_http, _config.Endpoint, _config.Pat);
            if (string.IsNullOrEmpty(result.Error))
            {
                _tags.Clear();
                _tags.AddRange(result.Tags);
                TagStore.Save(_tags);
            }
            return result;
        }

        async void RefreshTags(bool silent)
        {
            if (string.IsNullOrEmpty(_config.Pat))
            {
                if (!silent) Notify("请先在「设置…」里填写 API Key（PAT）");
                return;
            }
            TagFetchResult result = await FetchTagsCoreAsync();
            if (!string.IsNullOrEmpty(result.Error))
            {
                // 静默刷新失败时，权限不足只提示一次，避免每次启动都弹气泡。
                if (!silent) Notify(result.Error);
                else if (result.PermissionDenied && !_tagDeniedNotified)
                {
                    _tagDeniedNotified = true;
                    Notify("当前 PAT 缺少 memos:read，标签补全暂不可用");
                }
                return;
            }
            if (!silent) Notify("标签已更新：" + _tags.Count + " 个");
        }

        async Task<string> RefreshTagsFromPopupAsync()
        {
            if (string.IsNullOrEmpty(_config.Pat)) return "";
            TagFetchResult result = await FetchTagsCoreAsync();
            return string.IsNullOrEmpty(result.Error) ? "" : result.Error;
        }

        static void OpenTraySettings()
        {
            // Windows 11 没有直接定位「其他系统托盘图标」的 URI，退到任务栏设置页。
            try { Process.Start("ms-settings:taskbar"); }
            catch { }
        }

        void OpenIndexSite()
        {
            string site = TasksApi.SiteBase(_config.Endpoint);
            if (site.Length == 0) { Notify("请先在「设置…」中填写接口地址"); return; }
            OpenWeb(site);
        }

        async void RefreshTasksFromMenu()
        {
            if (string.IsNullOrEmpty(_config.Pat))
            {
                Notify("请先在「设置…」中填写 API Key（PAT）");
                return;
            }
            try
            {
                await _taskService.RefreshAllAsync(true);
                CheckTaskAlerts();
                string error = _taskService.LastError("today");
                Notify(error.Length > 0 ? error : "任务已刷新");
            }
            catch { Notify("任务刷新失败，请稍后重试"); }
        }

        void Notify(string message)
        {
            try { _icon.ShowBalloonTip(2500, "TriPress 小工具 for Win", message, ToolTipIcon.Info); }
            catch { }
        }

        void NotifyDueTask(string message, string url)
        {
            _notificationUrl = url ?? "";
            try { _icon.ShowBalloonTip(8000, "任务到期", message, ToolTipIcon.Info); }
            catch { }
        }

        static void OpenWeb(string url)
        {
            if (string.IsNullOrEmpty(url)) return;
            try { Process.Start(url); }
            catch { }
        }

        void ExitApp()
        {
            _taskAlertTimer.Stop();
            _taskAlertTimer.Dispose();
            _taskRefreshTimer.Stop();
            _taskRefreshTimer.Dispose();
            if (_settings != null && !_settings.IsDisposed) _settings.Dispose();
            _icon.Visible = false;
            _icon.Dispose();
            _http.Dispose();
            ExitThread();
        }
    }

    internal sealed class TaskCard
    {
        internal string Uid = "", AlertKey = "", Title = "", Content = "", DueText = "", TagsText = "";
        internal int Priority;
        internal bool InProgress, Overdue;
        internal DateTime? DueAt;

        internal string PriorityLabel
        {
            get
            {
                if (Priority == 5) return "高优先级";
                if (Priority == 3) return "中优先级";
                if (Priority == 1) return "低优先级";
                return "无优先级";
            }
        }

        internal string Body
        {
            get
            {
                string body = (InProgress ? "▶ " : "") + Title;
                if (Content.Length > 0) body += "  " + Content;
                return body;
            }
        }
    }

    // Tri-Index 私有任务只读展示：按视图拉取 /openapi/tasks，仅显示未完成（OPEN / IN_PROGRESS）任务。
    static class TasksApi
    {
        internal static readonly string[] ViewKeys = { "next7days", "today", "tomorrow", "inbox", "all" };
        internal static readonly string[] ViewLabels = { "最近7天", "今天", "明天", "收集箱", "全部任务" };

        internal static string IanaTimeZone()
        {
            string id = TimeZoneInfo.Local.Id ?? "";
            if (id.IndexOf('/') >= 0) return id;
            switch (id)
            {
                case "China Standard Time": return "Asia/Shanghai";
                case "Taipei Standard Time": return "Asia/Taipei";
                case "Tokyo Standard Time": return "Asia/Tokyo";
                case "Korea Standard Time": return "Asia/Seoul";
                case "Singapore Standard Time": return "Asia/Singapore";
                case "India Standard Time": return "Asia/Kolkata";
                case "UTC": return "UTC";
                case "GMT Standard Time": return "Europe/London";
                case "W. Europe Standard Time": return "Europe/Berlin";
                case "Eastern Standard Time": return "America/New_York";
                case "Central Standard Time": return "America/Chicago";
                case "Mountain Standard Time": return "America/Denver";
                case "Pacific Standard Time": return "America/Los_Angeles";
                case "AUS Eastern Standard Time": return "Australia/Sydney";
                default: return "Asia/Shanghai";
            }
        }

        internal static string TasksEndpoint(string endpoint)
        {
            string trimmed = (endpoint ?? "").TrimEnd('/');
            int slash = trimmed.LastIndexOf('/');
            return slash > 0 ? trimmed.Substring(0, slash) + "/tasks" : trimmed + "/tasks";
        }

        internal static string Url(string endpoint, string view)
        {
            return TasksEndpoint(endpoint) + "?view=" + Uri.EscapeDataString(view) + "&limit=100&tz=" + Uri.EscapeDataString(IanaTimeZone());
        }

        internal static string SiteBase(string endpoint)
        {
            Uri uri;
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out uri)) return "";
            return uri.GetLeftPart(UriPartial.Authority);
        }

        internal static string TaskUrl(string endpoint, string uid)
        {
            string site = SiteBase(endpoint);
            if (site.Length == 0 || string.IsNullOrEmpty(uid)) return "";
            return site + "/tasks/" + Uri.EscapeDataString(uid);
        }

        internal static string TasksUrl(string endpoint)
        {
            string site = SiteBase(endpoint);
            return site.Length == 0 ? "" : site + "/tasks";
        }

        internal static bool TryDueAt(Dictionary<string, object> task, DateTime now, out DateTime dueAt, out string key)
        {
            dueAt = DateTime.MinValue;
            key = "";
            string uid = Text(task, "uid");
            if (string.IsNullOrEmpty(uid)) return false;
            string mode = Text(task, "time_mode");
            if (mode == "ALL_DAY")
            {
                string day = Text(task, "due_date");
                DateTime date;
                if (day.Length < 10 || !DateTime.TryParseExact(day.Substring(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return false;
                dueAt = date;
                key = uid + "|ALL_DAY|" + day.Substring(0, 10);
                return true;
            }
            if (mode == "FLOATING")
            {
                string local = Text(task, "due_local");
                DateTime dt;
                if (local.Length < 16 || !DateTime.TryParseExact(local.Substring(0, 16), "yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt)) return false;
                dueAt = dt;
                key = uid + "|FLOATING|" + local.Substring(0, 16);
                return true;
            }
            if (mode == "FIXED")
            {
                long ts = Number(task, "due_ts");
                if (ts <= 0) return false;
                dueAt = DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime().DateTime;
                key = uid + "|FIXED|" + ts;
                return true;
            }
            return false;
        }

        internal static List<TaskCard> CollectDue(string payload, DateTime now, Func<string, bool> isNotified)
        {
            object root = Json.Parse(payload);
            var tasks = Json.AsArray(Json.Get(root, "tasks"));
            var cards = new List<TaskCard>();
            if (tasks == null) return new List<TaskCard>();
            string today = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (var value in tasks)
            {
                var task = value as Dictionary<string, object>;
                if (task == null || !IsCurrent(task)) continue;
                cards.Add(ToCard(task, now, today));
            }
            return CollectDueCards(cards, now, isNotified);
        }

        internal static List<TaskCard> CollectDueCards(IEnumerable<TaskCard> cards, DateTime now, Func<string, bool> isNotified)
        {
            var due = new List<TaskCard>();
            if (cards == null) return due;
            foreach (TaskCard card in cards)
            {
                if (card == null || string.IsNullOrEmpty(card.AlertKey) || !card.DueAt.HasValue) continue;
                if (card.DueAt.Value > now) continue;
                if (isNotified != null && isNotified(card.AlertKey)) continue;
                due.Add(card);
            }
            return due;
        }

        internal static List<TaskCard> FormatTasks(string payload, DateTime now)
        {
            object root = Json.Parse(payload);
            var tasks = Json.AsArray(Json.Get(root, "tasks"));
            if (tasks == null)
            {
                var message = Json.Get(root, "error", "message") as string;
                throw new FormatException(string.IsNullOrEmpty(message) ? "任务响应格式异常" : message);
            }
            var cards = new List<TaskCard>();
            string today = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (var value in tasks)
            {
                var task = value as Dictionary<string, object>;
                if (task == null || !IsCurrent(task)) continue;
                cards.Add(ToCard(task, now, today));
            }
            SortByDue(cards);
            return cards;
        }

        internal static void SortByDue(List<TaskCard> cards)
        {
            if (cards == null || cards.Count < 2) return;
            cards.Sort(delegate(TaskCard a, TaskCard b)
            {
                bool aDue = a != null && a.DueAt.HasValue;
                bool bDue = b != null && b.DueAt.HasValue;
                if (aDue && bDue)
                {
                    int byTime = a.DueAt.Value.CompareTo(b.DueAt.Value);
                    if (byTime != 0) return byTime;
                    return string.Compare(a.Title ?? "", b.Title ?? "", StringComparison.OrdinalIgnoreCase);
                }
                if (aDue) return -1;
                if (bDue) return 1;
                return string.Compare((a == null ? "" : a.Title) ?? "", (b == null ? "" : b.Title) ?? "", StringComparison.OrdinalIgnoreCase);
            });
        }

        static string Flatten(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var text = new StringBuilder(value.Length);
            bool space = false;
            foreach (char c in value)
            {
                if (char.IsWhiteSpace(c)) { space = true; continue; }
                if (space && text.Length > 0) text.Append(' ');
                space = false;
                text.Append(c);
            }
            return text.ToString();
        }

        static bool IsCurrent(Dictionary<string, object> task)
        {
            if (Json.Get(task, "deleted_ts") != null || Json.Get(task, "archived_ts") != null) return false;
            string status = Json.Get(task, "status") as string;
            return status == "OPEN" || status == "IN_PROGRESS";
        }

        static string Text(Dictionary<string, object> task, string key)
        {
            var value = Json.Get(task, key) as string;
            return value ?? "";
        }

        static long Number(Dictionary<string, object> task, string key)
        {
            var value = Json.Get(task, key);
            if (value is double) return (long)(double)value;
            return 0;
        }

        internal static TaskCard ToCard(Dictionary<string, object> task, DateTime now, string today)
        {
            var card = new TaskCard();
            card.Uid = Text(task, "uid");
            card.Title = Flatten(Text(task, "title"));
            card.Content = Flatten(Text(task, "content"));
            card.Priority = (int)Number(task, "priority");
            card.InProgress = Text(task, "status") == "IN_PROGRESS";
            bool overdue;
            card.DueText = DueText(task, now, today, out overdue);
            card.Overdue = overdue;
            DateTime dueAt;
            string alertKey;
            if (TryDueAt(task, now, out dueAt, out alertKey))
            {
                card.DueAt = dueAt;
                card.AlertKey = alertKey;
            }
            var tags = Json.AsArray(Json.Get(task, "tags"));
            if (tags != null && tags.Count > 0)
            {
                var text = new StringBuilder();
                for (int i = 0; i < tags.Count; i++)
                {
                    var tag = tags[i] as string;
                    if (string.IsNullOrEmpty(tag)) continue;
                    if (text.Length > 0) text.Append(' ');
                    text.Append('#').Append(tag);
                }
                card.TagsText = text.ToString();
            }
            return card;
        }

        static string DueText(Dictionary<string, object> task, DateTime now, string today, out bool overdue)
        {
            overdue = false;
            string mode = Text(task, "time_mode");
            if (mode == "ALL_DAY")
            {
                string day = Text(task, "due_date");
                if (day.Length < 10) return "";
                if (string.CompareOrdinal(day, today) < 0) { overdue = true; return "逾期 " + ShortDay(day, now); }
                if (day == today) return "今天";
                return ShortDay(day, now);
            }
            if (mode == "FLOATING")
            {
                string local = Text(task, "due_local");
                if (local.Length < 16) return "";
                overdue = string.CompareOrdinal(local, now.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture)) < 0;
                string display = local.StartsWith(today, StringComparison.Ordinal)
                    ? (overdue ? local.Substring(11, 5) : "今天 " + local.Substring(11, 5))
                    : local.Substring(5, 5).Replace('-', '/') + " " + local.Substring(11, 5);
                return (overdue ? "逾期 " : "") + display;
            }
            if (mode == "FIXED")
            {
                long ts = Number(task, "due_ts");
                if (ts <= 0) return "";
                var local = DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime();
                overdue = local.DateTime < now;
                string display = local.Date == now.Date
                    ? "今天 " + local.ToString("HH:mm", CultureInfo.InvariantCulture)
                    : local.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
                return (overdue ? "逾期 " : "") + display;
            }
            return "";
        }

        static string ShortDay(string day, DateTime now)
        {
            if (day.Length >= 10 && day.StartsWith(now.Year.ToString(CultureInfo.InvariantCulture) + "-", StringComparison.Ordinal))
                return day.Substring(5, 5).Replace('-', '/');
            return day.Length >= 10 ? day.Substring(0, 10) : day;
        }
    }

    // 已弹出到期通知的任务记录（key = 任务 uid + 计划时间），避免轮询或重启后重复提醒。
    sealed class TaskAlertStore
    {
        readonly string _path;
        readonly HashSet<string> _keys = new HashSet<string>(StringComparer.Ordinal);

        internal TaskAlertStore(string path)
        {
            _path = path;
            try
            {
                if (!File.Exists(path)) return;
                foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
                {
                    string key = line.Trim();
                    if (key.Length > 0) _keys.Add(key);
                }
            }
            catch { }
        }

        internal bool Contains(string key)
        {
            return !string.IsNullOrEmpty(key) && _keys.Contains(key);
        }

        internal void Add(string key)
        {
            if (string.IsNullOrEmpty(key) || !_keys.Add(key)) return;
            try
            {
                string directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                var list = new List<string>(_keys);
                if (list.Count > 1000) list = list.GetRange(list.Count - 1000, 1000);
                string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllLines(temp, list, new UTF8Encoding(false));
                if (File.Exists(_path)) File.Replace(temp, _path, null); else File.Move(temp, _path);
            }
            catch { }
        }
    }

    // 任务本地缓存：按视图保存卡片与拉取时间；10 分钟内复用缓存，后台每 10 分钟强制刷新一次。
    sealed class TaskService
    {
        internal static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(10);

        sealed class CacheEntry
        {
            internal DateTime FetchedUtc = DateTime.MinValue;
            internal List<TaskCard> Cards = new List<TaskCard>();
        }

        readonly Config _config;
        readonly HttpClient _http;
        readonly string _cachePath;
        readonly Dictionary<string, CacheEntry> _views = new Dictionary<string, CacheEntry>(StringComparer.Ordinal);
        readonly Dictionary<string, string> _errors = new Dictionary<string, string>(StringComparer.Ordinal);
        readonly HashSet<string> _refreshing = new HashSet<string>(StringComparer.Ordinal);
        internal event Action<string> Updated;

        internal TaskService(Config config, HttpClient http)
        {
            _config = config;
            _http = http;
            _cachePath = Path.Combine(Config.DirPath, "tasks-cache.json");
            LoadCache();
        }

        internal List<TaskCard> GetCards(string view)
        {
            CacheEntry entry;
            return _views.TryGetValue(view, out entry) ? entry.Cards : null;
        }

        internal string LastError(string view)
        {
            string value;
            return _errors.TryGetValue(view, out value) ? value : "";
        }

        internal bool IsRefreshing(string view)
        {
            return _refreshing.Contains(view);
        }

        internal bool IsStale(string view)
        {
            CacheEntry entry;
            if (!_views.TryGetValue(view, out entry)) return true;
            if (entry.FetchedUtc == DateTime.MinValue) return true;
            return DateTime.UtcNow - entry.FetchedUtc >= RefreshInterval;
        }

        internal async Task EnsureFreshAsync(string view)
        {
            if (!IsStale(view)) return;
            await FetchAsync(view);
        }

        internal async Task RefreshAllStaleAsync()
        {
            foreach (string view in TasksApi.ViewKeys)
                if (IsStale(view)) await FetchAsync(view);
        }

        internal async Task RefreshAllAsync(bool force)
        {
            foreach (string view in TasksApi.ViewKeys)
                if (force || IsStale(view)) await FetchAsync(view);
        }

        async Task FetchAsync(string view)
        {
            if (string.IsNullOrEmpty(_config.Pat)) { SetError(view, "请先在设置中填写 API Key"); return; }
            if (_refreshing.Contains(view)) return;
            _refreshing.Add(view);
            try
            {
                string url = TasksApi.Url(_config.Endpoint, view);
                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _config.Pat);
                    using (var response = await _http.SendAsync(request))
                    {
                        string payload = await response.Content.ReadAsStringAsync();
                        int code = (int)response.StatusCode;
                        if (code == 200)
                        {
                            List<TaskCard> cards;
                            try { cards = TasksApi.FormatTasks(payload, DateTime.Now); }
                            catch (FormatException error) { SetError(view, "任务响应异常：" + error.Message); return; }
                            var entry = new CacheEntry { FetchedUtc = DateTime.UtcNow, Cards = cards };
                            _views[view] = entry;
                            _errors.Remove(view);
                            SaveCache();
                            RaiseUpdated(view);
                        }
                        else if (code == 401) SetError(view, "API Key 无效或已撤销");
                        else if (code == 403) SetError(view, "API Key 缺少 tasks:read 权限，请在 Tri-Index 允许任务读取");
                        else if (code == 429) SetError(view, "触发限流，请稍后重试");
                        else SetError(view, "加载任务失败：HTTP " + code + Api.ErrorHint(payload));
                    }
                }
            }
            catch (Exception error)
            {
                SetError(view, "网络异常：" + error.Message);
            }
            finally
            {
                _refreshing.Remove(view);
            }
        }

        void SetError(string view, string message)
        {
            _errors[view] = message;
            RaiseUpdated(view);
        }

        void RaiseUpdated(string view)
        {
            var handler = Updated;
            if (handler != null) handler(view);
        }

        static string CacheText(Dictionary<string, object> node, string key)
        {
            return (Json.Get(node, key) as string) ?? "";
        }

        static bool CacheBool(Dictionary<string, object> node, string key)
        {
            object value = Json.Get(node, key);
            return value is bool && (bool)value;
        }

        void LoadCache()
        {
            try
            {
                if (!File.Exists(_cachePath)) return;
                object root = Json.Parse(File.ReadAllText(_cachePath, Encoding.UTF8));
                var views = Json.Get(root, "views") as Dictionary<string, object>;
                if (views == null) return;
                foreach (var pair in views)
                {
                    var obj = pair.Value as Dictionary<string, object>;
                    if (obj == null) continue;
                    var entry = new CacheEntry();
                    string fetched = CacheText(obj, "fetched");
                    DateTime fetchedUtc;
                    if (fetched.Length > 0 && DateTime.TryParse(fetched, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out fetchedUtc))
                        entry.FetchedUtc = fetchedUtc.ToUniversalTime();
                    var array = Json.Get(obj, "cards") as List<object>;
                    if (array != null)
                    {
                        foreach (var value in array)
                        {
                            var node = value as Dictionary<string, object>;
                            if (node == null) continue;
                            var card = new TaskCard();
                            card.Uid = CacheText(node, "uid");
                            card.AlertKey = CacheText(node, "alertKey");
                            card.Title = CacheText(node, "title");
                            card.Content = CacheText(node, "content");
                            card.DueText = CacheText(node, "due");
                            card.TagsText = CacheText(node, "tags");
                            object priority = Json.Get(node, "priority");
                            card.Priority = priority is double ? (int)(double)priority : 0;
                            card.InProgress = CacheBool(node, "inProgress");
                            card.Overdue = CacheBool(node, "overdue");
                            string dueAt = CacheText(node, "dueAt");
                            DateTime dueValue;
                            if (dueAt.Length > 0 && DateTime.TryParseExact(dueAt, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out dueValue))
                                card.DueAt = dueValue;
                            entry.Cards.Add(card);
                        }
                    }
                    TasksApi.SortByDue(entry.Cards);
                    _views[pair.Key] = entry;
                }
            }
            catch { }
        }

        void SaveCache()
        {
            try
            {
                Directory.CreateDirectory(Config.DirPath);
                var text = new StringBuilder();
                text.Append("{\"views\":{");
                bool firstView = true;
                foreach (string view in TasksApi.ViewKeys)
                {
                    CacheEntry entry;
                    if (!_views.TryGetValue(view, out entry)) continue;
                    if (!firstView) text.Append(',');
                    firstView = false;
                    text.Append(Api.JsonString(view))
                        .Append(":{\"fetched\":").Append(Api.JsonString(entry.FetchedUtc.ToString("o", CultureInfo.InvariantCulture)))
                        .Append(",\"cards\":[");
                    for (int i = 0; i < entry.Cards.Count; i++)
                    {
                        if (i > 0) text.Append(',');
                        TaskCard card = entry.Cards[i];
                        text.Append("{\"uid\":").Append(Api.JsonString(card.Uid))
                            .Append(",\"alertKey\":").Append(Api.JsonString(card.AlertKey))
                            .Append(",\"title\":").Append(Api.JsonString(card.Title))
                            .Append(",\"content\":").Append(Api.JsonString(card.Content))
                            .Append(",\"due\":").Append(Api.JsonString(card.DueText))
                            .Append(",\"tags\":").Append(Api.JsonString(card.TagsText))
                            .Append(",\"priority\":").Append(card.Priority.ToString(CultureInfo.InvariantCulture))
                            .Append(",\"inProgress\":").Append(card.InProgress ? "true" : "false")
                            .Append(",\"overdue\":").Append(card.Overdue ? "true" : "false")
                            .Append(",\"dueAt\":").Append(Api.JsonString(card.DueAt.HasValue ? card.DueAt.Value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) : ""))
                            .Append('}');
                    }
                    text.Append("]}");
                }
                text.Append("}}");
                string temp = _cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, text.ToString(), new UTF8Encoding(false));
                if (File.Exists(_cachePath)) File.Replace(temp, _cachePath, null); else File.Move(temp, _cachePath);
            }
            catch { }
        }
    }

    sealed class MemoForm : Form
    {
        const int MaxLength = 65536;
        const int TagPopupRows = 7;

        readonly Config _config;
        readonly HttpClient _http;
        readonly Action<string> _notify;
        readonly Func<List<string>> _tagSource;
        readonly TaskService _tasks;
        readonly Func<Task<string>> _refreshTags;
        readonly TabControl _tasksTabs;
        readonly Button _refreshButton;
        readonly System.Windows.Forms.Timer _refreshFeedbackTimer;
        bool _refreshingAll;
        readonly Dictionary<string, ListBox> _taskLists;
        readonly Font _taskBodyFont;
        readonly Font _taskMetaFont;
        readonly TextBox _input;
        readonly Label _hint;
        readonly Button _send;
        readonly ListBox _tags;
        readonly System.Windows.Forms.Timer _hideTimer;
        readonly List<string> _tagMatches = new List<string>();
        bool _busy;
        string _memoId;
        string _memoContent;
        int _tagHash = -1;
        string _tagToken;

        internal MemoForm(Config config, HttpClient http, Action<string> notify, Func<List<string>> tagSource, TaskService tasks, Func<Task<string>> refreshTags)
        {
            _config = config;
            _http = http;
            _notify = notify;
            _tagSource = tagSource;
            _tasks = tasks;
            _refreshTags = refreshTags;
            _tasks.Updated += OnTasksUpdated;
            _taskLists = new Dictionary<string, ListBox>();

            Text = "TriPress 小工具 for Win · 记录";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.Dpi;
            KeyPreview = true;
            ClientSize = new Size(400, 470);
            _taskBodyFont = new Font("Microsoft YaHei UI", 9f);
            _taskMetaFont = new Font("Microsoft YaHei UI", 8.25f);

            _tasksTabs = new TabControl();
            _tasksTabs.Font = new Font("Microsoft YaHei UI", 8.5f);
            _tasksTabs.TabStop = false;
            _tasksTabs.SetBounds(10, 10, ClientSize.Width - 20, 214);
            _tasksTabs.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            for (int i = 0; i < TasksApi.ViewKeys.Length; i++)
            {
                var page = new TabPage(TasksApi.ViewLabels[i]);
                page.Padding = new Padding(2);
                var list = new ListBox();
                list.Dock = DockStyle.Fill;
                list.BorderStyle = BorderStyle.None;
                list.IntegralHeight = false;
                list.SelectionMode = SelectionMode.None;
                list.TabStop = false;
                list.DrawMode = DrawMode.OwnerDrawVariable;
                list.BackColor = Color.White;
                list.Font = _taskBodyFont;
                list.ForeColor = Color.FromArgb(40, 40, 40);
                list.MeasureItem += OnTaskMeasureItem;
                list.DrawItem += OnTaskDrawItem;
                list.MouseDoubleClick += OnTaskDoubleClick;
                page.Controls.Add(list);
                _tasksTabs.TabPages.Add(page);
                _taskLists[TasksApi.ViewKeys[i]] = list;
            }
            string initialView = LoadSelectedTaskView();
            int initialIndex = 1;
            for (int i = 0; i < TasksApi.ViewKeys.Length; i++)
                if (TasksApi.ViewKeys[i] == initialView) initialIndex = i;
            _tasksTabs.SelectedIndex = initialIndex;
            _tasksTabs.SelectedIndexChanged += delegate
            {
                string view = SelectedTaskView();
                SaveSelectedTaskView(view);
                RefreshTasks(view);
            };
            Controls.Add(_tasksTabs);
            _refreshButton = new Button { Text = "刷新", Font = new Font("Microsoft YaHei UI", 8.25f) };
            _refreshButton.SetBounds(ClientSize.Width - 74, 12, 64, 22);
            _refreshButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _refreshButton.Click += delegate { RefreshTasksAndTags(); };
            Controls.Add(_refreshButton);
            _refreshButton.BringToFront();
            _refreshFeedbackTimer = new System.Windows.Forms.Timer { Interval = 3000 };
            _refreshFeedbackTimer.Tick += delegate
            {
                _refreshFeedbackTimer.Stop();
                if (!IsDisposed) _refreshButton.Text = "刷新";
            };

            _input = new TextBox();
            _input.Multiline = true;
            _input.AcceptsReturn = true;
            _input.ScrollBars = ScrollBars.Vertical;
            _input.BorderStyle = BorderStyle.FixedSingle;
            _input.MaxLength = MaxLength;
            _input.Font = new Font("Microsoft YaHei UI", 10.5f);
            _input.SetBounds(10, 232, ClientSize.Width - 20, ClientSize.Height - 284);
            _input.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            _input.KeyDown += OnInputKeyDown;
            _input.KeyUp += delegate(object sender, KeyEventArgs e)
            {
                // 方向键只在候选列表里移动选择，不重建列表
                if (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down) return;
                RefreshTagPopup();
            };
            _input.MouseUp += delegate { RefreshTagPopup(); };
            _input.TextChanged += delegate
            {
                UpdateHint();
                RefreshTagPopup();
            };

            _hint = new Label();
            _hint.AutoSize = false;
            _hint.TextAlign = ContentAlignment.MiddleLeft;
            _hint.ForeColor = Color.FromArgb(96, 96, 96);
            _hint.SetBounds(12, ClientSize.Height - 44, ClientSize.Width - 160, 32);
            _hint.Anchor = AnchorStyles.Left | AnchorStyles.Bottom | AnchorStyles.Right;

            _send = new Button();
            _send.Text = "发送 (Ctrl+Enter)";
            _send.SetBounds(ClientSize.Width - 142, ClientSize.Height - 46, 132, 30);
            _send.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
            _send.Click += delegate { Send(); };

            _tags = new ListBox();
            _tags.Font = new Font("Microsoft YaHei UI", 9.5f);
            _tags.IntegralHeight = false;
            _tags.BorderStyle = BorderStyle.FixedSingle;
            _tags.TabStop = false;
            _tags.Visible = false;
            _tags.MouseDown += OnTagListMouseDown;

            _hideTimer = new System.Windows.Forms.Timer { Interval = 1400 };
            _hideTimer.Tick += delegate
            {
                _hideTimer.Stop();
                Hide();
            };

            Controls.Add(_input);
            Controls.Add(_hint);
            Controls.Add(_send);
            Controls.Add(_tags);
            FormClosing += OnFormClosing;
            KeyDown += delegate(object sender, KeyEventArgs e)
            {
                // 鼠标点过任务标签页后焦点可能不在文本框，仍可用 Esc 收起。
                if (e.KeyCode == Keys.Escape && !_input.Focused) { e.SuppressKeyPress = true; Hide(); }
            };
            UpdateHint();
        }

        void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            // 关闭按钮、Alt+F4 只隐藏；真正退出走托盘菜单。
            if (e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            Hide();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible) HideTagPopup();
        }

        void OnInputKeyDown(object sender, KeyEventArgs e)
        {
            if (_tags.Visible)
            {
                if (e.KeyCode == Keys.Down) { MoveTagSelection(1); e.SuppressKeyPress = true; return; }
                if (e.KeyCode == Keys.Up) { MoveTagSelection(-1); e.SuppressKeyPress = true; return; }
                if ((e.KeyCode == Keys.Enter || e.KeyCode == Keys.Tab) && !e.Control) { AcceptTag(); e.SuppressKeyPress = true; return; }
                if (e.KeyCode == Keys.Escape) { HideTagPopup(); e.SuppressKeyPress = true; return; }
            }
            if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; Hide(); return; }
            if (e.KeyCode == Keys.Enter && e.Control)
            {
                e.SuppressKeyPress = true;
                Send();
            }
        }

        internal void ShowPopup()
        {
            _hideTimer.Stop();
            if (!Visible)
            {
                var area = Screen.FromPoint(Cursor.Position).WorkingArea;
                Location = new Point(area.Right - Width - 12, area.Bottom - Height - 12);
            }
            Show();
            Activate();
            _input.Focus();
            _input.SelectionStart = _input.TextLength;
            RefreshTagPopup();
            RefreshTasks(SelectedTaskView());
        }

        // ---- 当前任务只读展示（本地缓存 + 10 分钟刷新） ----

        static string TaskTabPath { get { return Path.Combine(Config.DirPath, "tasks-tab.txt"); } }

        static string LoadSelectedTaskView()
        {
            try
            {
                if (File.Exists(TaskTabPath))
                {
                    string saved = File.ReadAllText(TaskTabPath, Encoding.UTF8).Trim();
                    foreach (string view in TasksApi.ViewKeys)
                        if (view == saved) return view;
                }
            }
            catch { }
            return "today";
        }

        static void SaveSelectedTaskView(string view)
        {
            try
            {
                Directory.CreateDirectory(Config.DirPath);
                File.WriteAllText(TaskTabPath, view, new UTF8Encoding(false));
            }
            catch { }
        }

        void OnTasksUpdated(string view)
        {
            if (!IsDisposed) ShowTaskView(view);
        }

        void ShowTaskView(string view)
        {
            ListBox list;
            if (!_taskLists.TryGetValue(view, out list) || list.IsDisposed) return;
            List<TaskCard> cards = _tasks.GetCards(view);
            string error = _tasks.LastError(view);
            if (cards != null && cards.Count > 0) { SetTaskLines(list, cards, null); return; }
            if (string.IsNullOrEmpty(_config.Pat)) { SetTaskLines(list, null, "请先在设置中填写 API Key"); return; }
            if (!string.IsNullOrEmpty(error)) { SetTaskLines(list, null, error); return; }
            if (cards != null) { SetTaskLines(list, null, "暂无任务"); return; }
            SetTaskLines(list, null, "正在加载任务…");
        }

        string SelectedTaskView()
        {
            int index = _tasksTabs.SelectedIndex;
            if (index < 0 || index >= TasksApi.ViewKeys.Length) return "today";
            return TasksApi.ViewKeys[index];
        }

        async void RefreshTasksAndTags()
        {
            if (_refreshingAll) return;
            _refreshingAll = true;
            _refreshFeedbackTimer.Stop();
            _refreshButton.Text = "刷新";
            _refreshButton.Enabled = false;
            string error = "";
            try
            {
                if (string.IsNullOrEmpty(_config.Pat))
                {
                    error = "请先在设置中填写 API Key";
                    ShowTaskView(SelectedTaskView());
                }
                else
                {
                    await _tasks.RefreshAllAsync(true);
                    ShowTaskView(SelectedTaskView());
                    foreach (string view in TasksApi.ViewKeys)
                    {
                        string viewError = _tasks.LastError(view);
                        if (viewError.Length > 0) { error = viewError; break; }
                    }
                    if (error.Length == 0 && _refreshTags != null)
                    {
                        string tagError = await _refreshTags();
                        if (!string.IsNullOrEmpty(tagError)) error = tagError;
                        RefreshTagPopup();
                    }
                }
            }
            catch { error = "刷新失败，请稍后重试"; }
            finally
            {
                _refreshingAll = false;
                if (!IsDisposed) _refreshButton.Enabled = true;
            }
            if (IsDisposed) return;
            if (error.Length == 0)
            {
                _refreshButton.Text = "刷新成功";
                _refreshFeedbackTimer.Stop();
                _refreshFeedbackTimer.Start();
            }
            else if (_notify != null)
            {
                _notify(error);
            }
        }

        void RefreshTasks(string view)
        {
            ShowTaskView(view);
            ListBox list;
            if (!_taskLists.TryGetValue(view, out list)) return;
            if (string.IsNullOrEmpty(_config.Pat)) return;
            if (_tasks.IsStale(view))
            {
                if (_tasks.GetCards(view) == null) SetTaskLines(list, null, "正在加载任务…");
                RefreshTasksAsync(view);
            }
        }

        async void RefreshTasksAsync(string view)
        {
            try { await _tasks.EnsureFreshAsync(view); }
            catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _refreshFeedbackTimer != null) _refreshFeedbackTimer.Dispose();
            if (disposing && _tasks != null) _tasks.Updated -= OnTasksUpdated;
            base.Dispose(disposing);
        }

        void SetTaskLines(ListBox list, List<TaskCard> cards, string notice)
        {
            if (list == null || list.IsDisposed) return;
            list.BeginUpdate();
            list.Items.Clear();
            if (notice != null)
            {
                list.Items.Add(notice);
                bool calm = notice == "暂无任务" || notice == "正在加载任务…";
                list.ForeColor = calm ? Color.FromArgb(120, 120, 120) : Color.FromArgb(178, 40, 40);
            }
            else
            {
                foreach (TaskCard card in cards) list.Items.Add(card);
                list.ForeColor = Color.FromArgb(40, 40, 40);
            }
            list.EndUpdate();
        }

        void OnTaskDoubleClick(object sender, MouseEventArgs e)
        {
            var list = sender as ListBox;
            if (list == null || e.Button != MouseButtons.Left) return;
            int index = list.IndexFromPoint(e.Location);
            if (index < 0 || index >= list.Items.Count) return;
            var card = list.Items[index] as TaskCard;
            if (card == null || string.IsNullOrEmpty(card.Uid)) return;
            string url = TasksApi.TaskUrl(_config.Endpoint, card.Uid);
            if (url.Length == 0) return;
            try { Process.Start(url); }
            catch { SetStatus("无法打开浏览器查看任务", true); }
        }

        void OnTaskMeasureItem(object sender, MeasureItemEventArgs e)
        {
            var list = sender as ListBox;
            if (list == null || e.Index < 0 || e.Index >= list.Items.Count) { e.ItemHeight = _taskMetaFont.Height + 18; return; }
            if (list.Items[e.Index] is TaskCard)
                e.ItemHeight = _taskBodyFont.Height * 2 + _taskMetaFont.Height + 14;
            else
                e.ItemHeight = _taskMetaFont.Height + 18;
        }

        void OnTaskDrawItem(object sender, DrawItemEventArgs e)
        {
            var list = sender as ListBox;
            if (list == null || e.Index < 0 || e.Index >= list.Items.Count) return;
            var g = e.Graphics;
            using (var background = new SolidBrush(list.BackColor)) g.FillRectangle(background, e.Bounds);
            var card = list.Items[e.Index] as TaskCard;
            if (card == null)
            {
                string notice = Convert.ToString(list.Items[e.Index]) ?? "";
                var noticeRect = new Rectangle(e.Bounds.Left + 8, e.Bounds.Top + 3, Math.Max(1, e.Bounds.Width - 16), Math.Max(1, e.Bounds.Height - 6));
                TextRenderer.DrawText(g, notice, _taskMetaFont, noticeRect, list.ForeColor,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
                return;
            }
            int left = e.Bounds.Left + 7;
            int right = e.Bounds.Right - 7;
            int width = Math.Max(20, right - left);
            int top = e.Bounds.Top + 3;
            List<string> lines = WrapTwoLines(g, card.Body, _taskBodyFont, width);
            Color bodyColor = card.InProgress ? Color.FromArgb(32, 90, 160) : Color.FromArgb(35, 35, 35);
            for (int i = 0; i < 2; i++)
            {
                string line = i < lines.Count ? lines[i] : "";
                if (line.Length == 0) continue;
                TextRenderer.DrawText(g, line, _taskBodyFont, new Point(left, top + i * _taskBodyFont.Height), bodyColor,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            }
            int metaY = top + _taskBodyFont.Height * 2 + 1;
            int metaHeight = _taskMetaFont.Height + 2;
            string metaLeft = card.PriorityLabel + " · " + (card.DueText.Length > 0 ? card.DueText : "未安排");
            Color metaColor = card.Overdue ? Color.FromArgb(190, 45, 45) : Color.FromArgb(105, 105, 105);
            TextRenderer.DrawText(g, metaLeft, _taskMetaFont, new Rectangle(left, metaY, width, metaHeight), metaColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            if (card.TagsText.Length > 0)
            {
                int leftWidth = TextRenderer.MeasureText(g, metaLeft, _taskMetaFont, new Size(int.MaxValue, int.MaxValue),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
                int tagWidth = width - leftWidth - 10;
                if (tagWidth > 24)
                {
                    var tagRect = new Rectangle(right - tagWidth, metaY, tagWidth, metaHeight);
                    TextRenderer.DrawText(g, card.TagsText, _taskMetaFont, tagRect, Color.FromArgb(52, 104, 160),
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                }
            }
            using (var pen = new Pen(Color.FromArgb(236, 236, 236)))
                g.DrawLine(pen, e.Bounds.Left + 6, e.Bounds.Bottom - 1, e.Bounds.Right - 6, e.Bounds.Bottom - 1);
        }

        static List<string> WrapTwoLines(Graphics g, string text, Font font, int width)
        {
            var lines = new List<string>();
            text = text ?? "";
            int index = 0;
            const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
            for (int lineNo = 0; lineNo < 2 && index < text.Length; lineNo++)
            {
                int start = index;
                int lastSpace = -1;
                int measured = 0;
                while (index < text.Length)
                {
                    char c = text[index];
                    int cw = TextRenderer.MeasureText(g, c.ToString(), font, new Size(1000, 100), flags).Width;
                    if (measured + cw > width && index > start)
                    {
                        if (lineNo == 0 && lastSpace > start && c != ' ') index = lastSpace + 1;
                        break;
                    }
                    if (c == ' ') lastSpace = index;
                    measured += cw;
                    index++;
                }
                string line = text.Substring(start, index - start).TrimEnd();
                if (lineNo == 1 && index < text.Length)
                {
                    const string ellipsis = "…";
                    while (line.Length > 0 &&
                           TextRenderer.MeasureText(g, line + ellipsis, font, new Size(1000, 100), flags).Width > width)
                        line = line.Substring(0, line.Length - 1).TrimEnd();
                    line += ellipsis;
                }
                lines.Add(line);
                while (index < text.Length && text[index] == ' ') index++;
            }
            return lines;
        }

        internal void FillFromClipboard()
        {
            string text = null;
            try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); }
            catch { }
            if (string.IsNullOrEmpty(text) || text.Trim().Length == 0)
            {
                SetStatus("剪贴板没有可用文本", true);
                return;
            }
            if (text.Length > MaxLength) text = text.Substring(0, MaxLength);
            _input.Text = text;
            _input.SelectionStart = _input.TextLength;
        }

        void UpdateHint()
        {
            SetStatus(_input.TextLength + " 字符 · Ctrl+Enter 发送 · # 标签补全 · Esc 隐藏", false);
        }

        void SetStatus(string message, bool error)
        {
            _hint.Text = message;
            _hint.ForeColor = error ? Color.FromArgb(178, 40, 40) : Color.FromArgb(96, 96, 96);
        }

        // ---- 标签补全 ----

        static bool IsTagChar(char c)
        {
            if (char.IsLetterOrDigit(c)) return true;
            return c == '_' || c == '-' || c == '/' || c == '.' || c == '+';
        }

        void RefreshTagPopup()
        {
            if (_tagSource == null || !Visible) { HideTagPopup(); return; }
            if (_input.SelectionLength > 0) { HideTagPopup(); return; }
            string text = _input.Text;
            int caret = _input.SelectionStart;
            int start = caret;
            while (start > 0 && IsTagChar(text[start - 1])) start--;
            if (start == 0 || text[start - 1] != '#') { HideTagPopup(); return; }
            string prefix = text.Substring(start, caret - start);
            if (prefix.Length == 0) { HideTagPopup(); return; }

            var all = _tagSource();
            if (all == null || all.Count == 0) { HideTagPopup(); return; }

            // 同一个补全片段重建列表时保留当前选中项，避免方向键后弹回第一项
            bool sameToken = _tags.Visible && prefix == _tagToken;
            int previous = _tags.SelectedIndex;

            _tagMatches.Clear();
            foreach (var tag in all)
                if (tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) _tagMatches.Add(tag);
            foreach (var tag in all)
            {
                if (_tagMatches.Count >= 300) break;
                if (!tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    tag.IndexOf(prefix, StringComparison.OrdinalIgnoreCase) >= 0) _tagMatches.Add(tag);
            }
            if (_tagMatches.Count == 0) { HideTagPopup(); return; }
            _tagHash = start - 1;
            _tagToken = prefix;
            ShowTagPopup(sameToken ? previous : 0);
        }

        void ShowTagPopup(int selected)
        {
            int count = Math.Min(_tagMatches.Count, 300);
            int itemHeight = _tags.Font.Height + 6;
            _tags.ItemHeight = itemHeight;
            _tags.BeginUpdate();
            _tags.Items.Clear();
            for (int i = 0; i < count; i++) _tags.Items.Add("#" + _tagMatches[i]);
            _tags.EndUpdate();

            int width = 180;
            int limit = Math.Min(count, 30);
            for (int i = 0; i < limit; i++)
            {
                int measured = TextRenderer.MeasureText("#" + _tagMatches[i], _tags.Font).Width + 26;
                if (measured > width) width = measured;
            }
            if (width > ClientSize.Width - 16) width = ClientSize.Width - 16;

            int rows = Math.Min(count, TagPopupRows);
            int height = rows * itemHeight + 4;
            Point caret = _input.GetPositionFromCharIndex(_tagHash);
            int x = _input.Left + caret.X;
            int y = _input.Top + caret.Y + itemHeight + 4;
            if (y + height > ClientSize.Height - 6) y = _input.Top + caret.Y - height;
            if (y < 2) y = 2;
            if (x + width > ClientSize.Width - 6) x = ClientSize.Width - width - 6;
            if (x < 2) x = 2;

            _tags.SetBounds(x, y, width, height);
            _tags.Visible = true;
            _tags.BringToFront();
            int index = selected;
            if (index < 0) index = 0;
            if (index >= _tags.Items.Count) index = _tags.Items.Count - 1;
            _tags.SelectedIndex = index;
            if (index >= 0) EnsureTagVisible(index);
        }

        void HideTagPopup()
        {
            _tags.Visible = false;
            _tagHash = -1;
            _tagToken = null;
        }

        // 让选中项始终落在可视行内（列表比弹窗高时会出现滚动）
        void EnsureTagVisible(int index)
        {
            int itemHeight = Math.Max(1, _tags.ItemHeight);
            int rows = Math.Max(1, _tags.ClientSize.Height / itemHeight);
            if (index < _tags.TopIndex) _tags.TopIndex = index;
            else if (index >= _tags.TopIndex + rows) _tags.TopIndex = index - rows + 1;
        }

        void MoveTagSelection(int delta)
        {
            int count = _tags.Items.Count;
            if (count == 0) return;
            int next = _tags.SelectedIndex + delta;
            if (next < 0) next = count - 1;
            if (next >= count) next = 0;
            _tags.SelectedIndex = next;
            EnsureTagVisible(next);
        }

        void OnTagListMouseDown(object sender, MouseEventArgs e)
        {
            int index = _tags.IndexFromPoint(e.Location);
            if (index < 0) return;
            _tags.SelectedIndex = index;
            AcceptTag();
            _input.Focus();
        }

        void AcceptTag()
        {
            if (!_tags.Visible || _tagHash < 0) return;
            int index = _tags.SelectedIndex;
            if (index < 0 || index >= _tagMatches.Count) { HideTagPopup(); return; }
            string tag = _tagMatches[index];
            string text = _input.Text;
            int caret = _input.SelectionStart;
            if (_tagHash > text.Length || caret > text.Length) { HideTagPopup(); return; }

            string replaced = text.Substring(0, _tagHash) + "#" + tag + text.Substring(caret);
            int position = _tagHash + 1 + tag.Length;
            if (position >= replaced.Length || !char.IsWhiteSpace(replaced[position]))
            {
                replaced = replaced.Insert(position, " ");
                position++;
            }
            _input.Text = replaced;
            _input.SelectionStart = position;
            HideTagPopup();
            _input.Focus();
        }

        // ---- 发送 ----

        async void Send()
        {
            if (_busy) return;
            if (string.IsNullOrEmpty(_config.Pat)) { SetStatus("请先在托盘菜单设置 API Key", true); return; }

            string content = _input.Text;
            if (content.Trim().Length == 0) { SetStatus("内容不能为空", true); _input.Focus(); return; }
            if (content.Length > MaxLength) { SetStatus("内容超过 " + MaxLength + " 字符", true); return; }

            // 同一份内容重试时复用 memoId（契约要求同 ID 同内容），改动后换新 ID。
            if (_memoId == null || _memoContent != content)
            {
                _memoId = Guid.NewGuid().ToString();
                _memoContent = content;
            }

            _busy = true;
            _send.Enabled = false;
            _hideTimer.Stop();
            HideTagPopup();
            SetStatus("发送中…", false);
            string url = Api.Url(_config.Endpoint, _memoId);
            string body = Api.BuildBody(content);

            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Post, url))
                {
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _config.Pat);
                    request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                    using (var response = await _http.SendAsync(request))
                    {
                        string payload = await response.Content.ReadAsStringAsync();
                        int code = (int)response.StatusCode;
                        if (code == 201 || code == 200)
                        {
                            _input.Clear();
                            _memoId = null;
                            _memoContent = null;
                            SetStatus("已保存 ✓", false);
                            _notify("已保存到 Memos");
                            _hideTimer.Start();
                        }
                        else if (code == 401) SetStatus("API Key 无效或已撤销，请在设置中更新", true);
                        else if (code == 403) SetStatus("API Key 缺少 write 权限" + Api.ErrorHint(payload), true);
                        else if (code == 409) { _memoId = null; SetStatus("同内容重试冲突，已重置，可再发一次", true); }
                        else if (code == 429) SetStatus("触发限流（每 Key 10 次/60 秒），请稍后", true);
                        else if (code == 413) SetStatus("内容过大（请求体超过 320 KiB）", true);
                        else SetStatus("保存失败：HTTP " + code + Api.ErrorHint(payload), true);
                    }
                }
            }
            catch (Exception error)
            {
                // 内容与 memoId 都保留，可以直接重试，服务端会按幂等处理。
                SetStatus("网络异常，可重试：" + error.Message, true);
            }
            finally
            {
                _busy = false;
                _send.Enabled = true;
            }
        }
    }

    sealed class SettingsForm : Form
    {
        readonly Config _config;
        readonly TextBox _pat, _endpoint;
        readonly Button _save;
        bool _saving;

        internal SettingsForm(Config config)
        {
            _config = config;
            Text = "TriPress 小工具 for Win · 设置";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = false;
            MaximizeBox = false;
            MinimizeBox = false;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(600, 300);

            AddLabel(this, "API Key（记录需 write；标签快速填写另需 memos:read）", 14, 16, 550, 22);
            _pat = AddText(this, config.Pat, 14, 42, 560);
            _pat.UseSystemPasswordChar = true;
            AddLabel(this, "接口地址（必填，例如 https://你的站点/openapi/memos）", 14, 82, 550, 20);
            _endpoint = AddText(this, config.Endpoint, 14, 108, 560);
            AddLabel(this, "PAT 形如 memos_pat_…，只会以加密形式保存在本机。\r\n沿用 TriPress 配置与标签缓存。\r\n「刷新标签」与标签补全需要 PAT 具备 memos:read 读取权限；仅记录笔记需要 write。", 14, 148, 560, 64);

            _save = new Button { Text = "保存" };
            _save.SetBounds(ClientSize.Width - 172, ClientSize.Height - 42, 74, 28);
            _save.Click += delegate { Save(); };
            var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel };
            cancel.SetBounds(ClientSize.Width - 90, ClientSize.Height - 42, 74, 28);
            Controls.Add(_save);
            Controls.Add(cancel);
            AcceptButton = _save;
            CancelButton = cancel;
            FormClosing += delegate(object sender, FormClosingEventArgs e) { if (_saving) { e.Cancel = true; return; } };
        }

        static Label AddLabel(Control parent, string text, int x, int y, int width, int height)
        {
            var label = new Label { Text = text, ForeColor = Color.FromArgb(90, 90, 90) };
            label.SetBounds(x, y, width, height);
            parent.Controls.Add(label);
            return label;
        }

        static TextBox AddText(Control parent, string text, int x, int y, int width)
        {
            var box = new TextBox { Text = text ?? "" };
            box.SetBounds(x, y, width, 24);
            parent.Controls.Add(box);
            return box;
        }

        internal void Save()
        {
            if (_saving) return;
            string pat = _pat.Text.Trim();
            string endpoint = _endpoint.Text.Trim();
            Uri endpointUri;
            if (pat.Length > 0 && !pat.StartsWith("memos_pat_", StringComparison.Ordinal))
            {
                Warn("PAT 应以 memos_pat_ 开头。");
                return;
            }
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out endpointUri) ||
                !string.IsNullOrEmpty(endpointUri.UserInfo) ||
                (endpointUri.Scheme != Uri.UriSchemeHttps && !(endpointUri.Scheme == Uri.UriSchemeHttp && endpointUri.IsLoopback)))
            {
                Warn("Memos 接口地址需为 HTTPS（本机调试可用 HTTP），不可包含用户名或密码。");
                return;
            }
            _saving = true;
            _save.Enabled = false;
            try
            {
                var snapshot = new Config { Pat = pat, Endpoint = endpoint };
                snapshot.Save();
                _config.Pat = pat;
                _config.Endpoint = endpoint;
            }
            catch
            {
                Warn("设置保存失败。请检查本地配置；不展示含凭据的错误详情。");
                return;
            }
            finally { _saving = false; if (!IsDisposed) _save.Enabled = true; }
            DialogResult = DialogResult.OK;
            Close();
        }

        void Warn(string text)
        {
            MessageBox.Show(this, text, "TriPress 小工具 for Win", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
