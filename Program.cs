using FluentFTP;
using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace NinjaCollector
{
    static class Program
    {
        static CancellationTokenSource _cts = new CancellationTokenSource();

        [STAThread]
        static void Main()
        {
            try
            {
                AppConfig.LoadConfig(); // Load file config.ini
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MyTrayApp());
            }
            catch (Exception ex)
            {
                LogToFile("CRASH STARTUP: " + ex.ToString());
            }
        }

        static void LogToFile(string msg)
        {
            try { File.AppendAllText("Debug.log", DateTime.Now.ToString("dd/MM HH:mm:ss") + " " + msg + Environment.NewLine); } catch { }
        }

        // --- CONFIG READER ---
        public static class AppConfig
        {
            public static string Server = "127.0.0.1";
            public static string Database = "ProductionDB";
            public static string User = "doanxem";
            public static string Pass = "123456";

            public static string DbConnectionString =>
                $"Server={Server};Database={Database};User Id={User};Password={Pass};";

            public static bool IsTestMode = false;
            public static int ScanIntervalMinutes = 5;
            public static string FtpHost = "127.0.0.1";
            public static string FtpUser = "admin";
            public static string FtpPass = "admin";
            public static string FtpRemotePath = "/";
            public static string LocalTestFolder = @"C:\Logs";
            public static List<string> IgnoreOptions = new List<string>();
            public static List<string> IgnoreVendors = new List<string>();

            public static void LoadConfig()
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.ini");
                if (File.Exists(path))
                {
                    foreach (var line in File.ReadAllLines(path))
                    {
                        if (string.IsNullOrWhiteSpace(line) || line.StartsWith(";") || line.StartsWith("[")) continue;
                        var p = line.Split(new[] { '=' }, 2);
                        if (p.Length == 2)
                        {
                            string k = p[0].Trim(), v = p[1].Trim();
                            if (k == "Server") Server = v;
                            else if (k == "Database") Database = v;
                            if (k == "IsTestMode") IsTestMode = v.ToLower() == "true";
                            else if (k == "ScanIntervalMinutes") int.TryParse(v, out ScanIntervalMinutes);
                            else if (k == "Host") FtpHost = v;
                            else if (k == "User") FtpUser = v;
                            else if (k == "Pass") FtpPass = v;
                            else if (k == "RemotePath") FtpRemotePath = v;
                            else if (k == "TestFolder") LocalTestFolder = v;
                            else if (k == "IgnoreOptions") IgnoreOptions.AddRange(v.Split(',').Select(x => x.Trim()));
                            else if (k == "IgnoreVendors") IgnoreVendors.AddRange(v.Split(',').Select(x => x.Trim()));
                        }
                    }
                }
            }
        }

        // --- TRAY APP ---
        public class MyTrayApp : ApplicationContext
        {
            public MyTrayApp()
            {
                var menu = new ContextMenuStrip();
                menu.Items.Add("Thoát", null, (s, e) => { _cts.Cancel(); Application.Exit(); });
                new NotifyIcon { Icon = SystemIcons.Application, ContextMenuStrip = menu, Visible = true, Text = "Ninja Collector" };
                Task.Run(() => StartLoop(_cts.Token));
            }
        }

        // --- MAIN LOOP ---
        static async Task StartLoop(CancellationToken token)
        {
            LogToFile("--- TOOL STARTED ---");
            try
            {
                CheckDatabaseConnection(); // Tạo bảng Full cột
            }
            catch (Exception ex) { LogToFile("LOI TAO DB: " + ex.Message); return; }

            var processed = GetProcessedFiles();

            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (AppConfig.IsTestMode)
                    {
                        if (Directory.Exists(AppConfig.LocalTestFolder))
                        {
                            foreach (var file in Directory.GetFiles(AppConfig.LocalTestFolder, "*.tar.gz"))
                            {
                                string name = Path.GetFileName(file);
                                FileInfo fi = new FileInfo(file);
                                if (processed.Contains(name)) continue;

                                if (fi.Length < 5120) // Lọc rác < 5KB
                                {
                                    MarkProcessed(name); processed.Add(name); continue;
                                }
                                LogToFile("Local: " + name);
                                using (var s = File.OpenRead(file)) XuLy(name, s, processed);
                            }
                        }
                    }
                    else
                    {
                        using (var ftp = new AsyncFtpClient(AppConfig.FtpHost, AppConfig.FtpUser, AppConfig.FtpPass))
                        {
                            await ftp.AutoConnect(token);
                            foreach (var item in await ftp.GetListing(AppConfig.FtpRemotePath, FtpListOption.Recursive, token))
                            {
                                if (token.IsCancellationRequested) break;
                                if (item.Type == FtpObjectType.File && item.Name.EndsWith(".tar.gz") && !processed.Contains(item.Name))
                                {
                                    if (item.Size < 5120)
                                    {
                                        MarkProcessed(item.Name); processed.Add(item.Name); continue;
                                    }
                                    LogToFile("FTP: " + item.Name);
                                    using (var s = await ftp.OpenRead(item.FullName, token: token)) XuLy(item.Name, s, processed);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) { LogToFile("ERROR: " + ex.Message); }

                await Task.Delay(AppConfig.IsTestMode ? 10000 : AppConfig.ScanIntervalMinutes * 60000, token);
            }
        }

        // --- LOGIC XỬ LÝ (ĐÃ CẬP NHẬT ĐỂ LẤY THÔNG TIN CHUNG) ---
        static void XuLy(string name, Stream s, HashSet<string> processed)
        {
            DateTime fileTime = GetTime(name);
            var results = ParseLog(name, s, fileTime);

            if (results.Count > 0)
            {
                int input = results.Count;
                var fails = results.Where(x => x.CBin != 1).ToList();
                int failQty = fails.Count;
                string lotNo = results[0].LotNo;

                // Lấy thông tin chung từ phần tử đầu tiên của Lot
                var first = results[0];

                LogToFile($"-> IN: {input} | FAIL: {failQty} | TIME: {fileTime}");

                if (failQty > 0) LuuLoi(fails, name);

                // --- GỌI HÀM LƯU THỐNG KÊ MỚI (FULL THAM SỐ) ---
                LuuThongKe(name, lotNo, input, input - failQty, failQty, fileTime,
                           first.Machine, first.PartNo, first.Fab, first.Tier, first.OptionVal, first.Vendor);
            }
            MarkProcessed(name); processed.Add(name);
        }

        static List<LogEntry> ParseLog(string name, Stream s, DateTime time)
        {
            string clean = name.Replace(".tar.gz", "");
            var p = clean.Split('_');

            // Parse thông tin file
            string mc = p.Length > 0 ? p[0].Replace("TS-", "") : "";
            string part = p.Length > 2 ? p[2] : "";
            string lot = p.Length > 3 ? p[3] : "";
            string fab = p.Length > 4 ? p[4] : "";
            string tier = "", opt = "";
            if (p.Length > 5 && p[5].Length > 0)
            {
                tier = p[5].Substring(0, 1);
                if (p[5].Length > 1) opt = p[5].Substring(1, 1);
            }
            if (AppConfig.IgnoreOptions.Contains(opt))
            {
                LogToFile($"[FILTER] Bo qua file {name} vi Option='{opt}'");
                return new List<LogEntry>(); // Trả về danh sách rỗng -> Coi như file ko có dữ liệu
            }

            string content = "";
            using (GZipStream gz = new GZipStream(s, CompressionMode.Decompress))
            using (StreamReader r = new StreamReader(gz)) content = r.ReadToEnd();

            string vendor = "Unknown";
            var vm = Regex.Match(content, @"\[PCB_VENDOR=(.*?)\]");
            if (vm.Success) vendor = vm.Groups[1].Value;

            if (AppConfig.IgnoreVendors.Contains(vendor))
            {
                LogToFile($"[FILTER] Bo qua file {name} vi Vendor='{vendor}'");
                return new List<LogEntry>(); // Trả về rỗng
            }

            var dict = new Dictionary<string, LogEntry>();

            foreach (Match m in Regex.Matches(content, @"LDUT_LOT\[\d+\]\s*:\s*([A-Z0-9]+),\s*DUT_SERIAL\[\d+\]\s*:\s*([A-F0-9]+).*?CBIN\s*:\s*(\d+).*?RCNT\s*:\s*([A-Za-z0-9]+)", RegexOptions.Singleline))
            {
                string ser = m.Groups[2].Value, pre = m.Groups[1].Value;
                if (ser == "00000000" || pre == "NOMODULENN") continue;

                string full = pre + ser;
                int cbin = int.Parse(m.Groups[3].Value);
                var e = new LogEntry
                {
                    Machine = mc,
                    PartNo = part,
                    LotNo = lot,
                    Fab = fab,
                    Tier = tier,
                    OptionVal = opt,
                    Vendor = vendor,
                    SerialNumber = full,
                    TestRound = m.Groups[4].Value,
                    CBin = cbin,
                    FinalErrorCode = (cbin == 1) ? "PASS" : "40" + cbin.ToString("D2"),
                    LogTime = time
                };
                if (dict.ContainsKey(full)) dict[full] = e; else dict.Add(full, e);
            }
            return dict.Values.ToList();
        }

        static DateTime GetTime(string name)
        {
            try
            {
                string t = name.Replace(".tar.gz", "").Split('_').Last();
                if (DateTime.TryParseExact(t, "yyyyMMddHHmmss", null, System.Globalization.DateTimeStyles.None, out DateTime d)) return d;
            }
            catch { }
            return DateTime.Now;
        }

        // --- DATABASE (FULL CỘT TRỌN ĐỜI) ---
        // Thay thế hàm KhoiTaoDatabase() bằng hàm này
        static void CheckDatabaseConnection()
        {
            try
            {
                using (var conn = new SqlConnection(AppConfig.DbConnectionString))
                {
                    conn.Open();
                    LogToFile("KET NOI SQL SERVER THANH CONG!");
                }
            }
            catch (Exception ex)
            {
                LogToFile("LOI KET NOI SQL: " + ex.Message);
                // Có thể throw ex để dừng chương trình nếu muốn
            }
        }

        static void LuuLoi(List<LogEntry> list, string fileName)
        {
            // Lấy chuỗi kết nối từ Config (Lát nữa mình sẽ nói cách sửa Config)
            string connectionString = AppConfig.DbConnectionString;

            try
            {
                using (var conn = new SqlConnection(connectionString))
                {
                    conn.Open();
                    using (var tr = conn.BeginTransaction())
                    {
                        foreach (var i in list)
                        {
                            // Câu lệnh Insert ĐÃ BỎ các cột Machine, PartNo, Fab...
                            string sql = @"INSERT INTO ErrorLogs 
                                   (LotNo, FileName, SerialNumber, TestRound, ErrorCode, LogTime)
                                   VALUES 
                                   (@lt, @fn, @sr, @rd, @er, @tm)";

                            using (var cmd = new SqlCommand(sql, conn, tr))
                            {
                                // Chỉ truyền các tham số cần thiết
                                cmd.Parameters.AddWithValue("@lt", i.LotNo);
                                cmd.Parameters.AddWithValue("@fn", fileName);
                                cmd.Parameters.AddWithValue("@sr", i.SerialNumber);
                                cmd.Parameters.AddWithValue("@rd", i.TestRound);
                                cmd.Parameters.AddWithValue("@er", i.FinalErrorCode);
                                cmd.Parameters.AddWithValue("@tm", i.LogTime);

                                cmd.ExecuteNonQuery();
                            }
                        }
                        tr.Commit();
                    }
                }
            }
            catch (Exception ex)
            {
                LogToFile("Lỗi SQL Insert ErrorLogs: " + ex.Message);
            }
        }

        // --- HÀM LƯU THỐNG KÊ MỚI (UPDATE) ---
        static void LuuThongKe(string fn, string ln, int inp, int outp, int fl, DateTime t,
                       string mc, string part, string fab, string tier, string opt, string ven)
        {
            string connectionString = AppConfig.DbConnectionString;

            try
            {
                using (var conn = new SqlConnection(connectionString))
                {
                    conn.Open();
                    string sql = @"INSERT INTO LotStatistics 
                           (FileName, LotNo, InputQty, OutputQty, FailQty, ProcessTime, 
                            Machine, PartNo, Fab, Tier, OptionVal, Vendor) 
                           VALUES 
                           (@fn, @ln, @in, @out, @fl, @tm, 
                            @mc, @pt, @fb, @tr, @op, @vn)";

                    using (var cmd = new SqlCommand(sql, conn))
                    {
                        cmd.Parameters.AddWithValue("@fn", fn);
                        cmd.Parameters.AddWithValue("@ln", ln);
                        cmd.Parameters.AddWithValue("@in", inp);
                        cmd.Parameters.AddWithValue("@out", outp);
                        cmd.Parameters.AddWithValue("@fl", fl);
                        cmd.Parameters.AddWithValue("@tm", t);

                        // Metadata vẫn lưu ở bảng này
                        cmd.Parameters.AddWithValue("@mc", mc);
                        cmd.Parameters.AddWithValue("@pt", part);
                        cmd.Parameters.AddWithValue("@fb", fab);
                        cmd.Parameters.AddWithValue("@tr", tier);
                        cmd.Parameters.AddWithValue("@op", opt);
                        cmd.Parameters.AddWithValue("@vn", ven);

                        cmd.ExecuteNonQuery();
                    }
                }
            }
            catch (Exception ex)
            {
                LogToFile("Lỗi SQL Insert LotStatistics: " + ex.Message);
            }
        }

        static void MarkProcessed(string n)
        {
            try
            {
                using (var conn = new SqlConnection(AppConfig.DbConnectionString))
                {
                    conn.Open();
                    // SQL Server dùng INSERT, nếu trùng khóa chính (Primary Key) sẽ lỗi, nên dùng try-catch hoặc check exists
                    // Ở đây mình dùng cách đơn giản: try catch lỗi duplicate
                    string sql = "INSERT INTO ProcessedFiles (FileName) VALUES (@n)";
                    using (var cmd = new SqlCommand(sql, conn))
                    {
                        cmd.Parameters.AddWithValue("@n", n);
                        cmd.ExecuteNonQuery();
                    }
                }
            }
            catch { } // Nếu lỗi (do trùng file) thì bỏ qua
        }

        static HashSet<string> GetProcessedFiles()
        {
            var s = new HashSet<string>();
            try
            {
                using (var conn = new SqlConnection(AppConfig.DbConnectionString))
                {
                    conn.Open();
                    using (var cmd = new SqlCommand("SELECT FileName FROM ProcessedFiles", conn))
                    using (var r = cmd.ExecuteReader())
                    {
                        while (r.Read()) s.Add(r["FileName"].ToString());
                    }
                }
            }
            catch (Exception ex) { LogToFile("Lỗi load ds file: " + ex.Message); }
            return s;
        }
    }
    public class LogEntry { public string Machine, PartNo, LotNo, Fab, Tier, OptionVal, Vendor, SerialNumber, TestRound, FinalErrorCode; public int CBin; public DateTime LogTime; }
}