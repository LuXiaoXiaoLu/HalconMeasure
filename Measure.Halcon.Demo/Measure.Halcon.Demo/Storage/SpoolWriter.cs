using System;
using System.Globalization;
using System.IO;
using System.Text;
using Measure.Halcon.Demo.Helper;

namespace Measure.Halcon.Demo.Storage
{
    /// <summary>
    /// 离线缓存（spool = 暂存、待处理）。数据库写不进去时，把测量结果追加到本地文本文件，
    /// 数据库恢复后再由重放器读回来补写。
    ///
    /// 设计约定（别改，改了下游读不回来）：
    /// 1. 一行一条记录，字段用竖线 | 分隔，只追加（append）不修改不覆盖。
    ///    这样即使断电，最坏只丢正在写的那一行，前面的行都是完整的。
    /// 2. 按天切文件：spool_yyyyMMdd.csv。文件名含日期，所以字典序 = 时间序。
    /// 3. 首行是列名，以 # 开头。读取端跳过 # 开头的行。
    /// 4. 时间统一存 UTC，格式 yyyy-MM-dd HH:mm:ss.fff，排除时区歧义。
    /// 5. 数值固定 4 位小数（对齐 DECIMAL(10,4)）；NaN / Infinity 写成空串，读回来当 NULL。
    /// 6. 编码 UTF-8 无 BOM（有 BOM 会污染第一行的第一个字符）。
    ///
    /// 线程安全：内部加锁，可在任意线程调用。
    /// 不抛异常：所有失败都包成 OperationResult 返回，避免调它的人（存储线程）被带崩。
    /// </summary>
    public class SpoolWriter
    {
        /// <summary>首行列名。重放器靠它确认文件格式没变。</summary>
        public const string ColumnHeader = "#WorkpieceId|Judge|DiameterMm|RowCenter|ColCenter|MeasuredAtUtc";

        /// <summary>文件名的前缀和扩展名，读取端按同样的规则找文件。</summary>
        public const string FilePrefix = "spool_";
        public const string FileExtension = ".csv";

        /// <summary>UTF-8 不带 BOM。静态复用，别每次 new。</summary>
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly LogHelper _log;
        private readonly string _dir;

        /// <summary>写文件必须串行。BlockingCollection 只有一个消费者，但关窗兜底可能并发，防一手。</summary>
        private readonly object _writeLock = new object();

        /// <summary>累计写入条数。用来控制"每 N 条才做一次目录清理"，避免每条都去遍历目录。</summary>
        private int _appendCount;

        /// <param name="log">日志。允许传 null（只测试写文件时）。</param>
        /// <param name="spoolDir">缓存目录。不传则用 exe 目录下的 data\spool。</param>
        public SpoolWriter(LogHelper log, string spoolDir = null)
        {
            _log = log;
            _dir = string.IsNullOrWhiteSpace(spoolDir)
                ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "spool")
                : spoolDir;
        }

        /// <summary>缓存目录的绝对路径，方便界面显示 / 现场找文件。
        /// （不叫 Directory，否则和 System.IO.Directory 撞名，类里每处都得写全名）</summary>
        public string SpoolDirectory => _dir;

        /// <summary>
        /// 把一条测量结果追加到当天的缓存文件。
        /// 成功 = 数据已经在磁盘上，可以放心丢弃内存里的那份。
        /// </summary>
        public OperationResult Append(MeasureInfo info)
        {
            if (info == null)
                return OperationResult.CreateFailResult("离线缓存失败：记录为空");

            string path = GetCurrentFile();

            try
            {
                lock (_writeLock)
                {
                    // AppendAllText 只负责建文件，不会建目录，目录得自己来
                    System.IO.Directory.CreateDirectory(_dir);

                    bool isNewFile = !File.Exists(path) || new FileInfo(path).Length == 0;

                    // 列名和数据行拼成一次写入：新文件时不会出现"只有列名没有数据"的半成品
                    string text = (isNewFile ? ColumnHeader + "\r\n" : string.Empty) + BuildLine(info);

                    File.AppendAllText(path, text, Utf8NoBom);
                }
            }
            catch (Exception ex)
            {
                // 磁盘满、目录无权限、文件被杀毒软件锁住，都会走这里。
                // 注意：这时候数据是真的没落地，上层必须把这个失败当回事。
                if (_log != null)
                    _log.Error("离线缓存写入失败：" + ex.Message);

                return OperationResult.CreateFailResult("离线缓存写入失败：" + ex.Message, ex);
            }

            // 每 200 条顺手清一次过期文件。低频动作，别每条都做
            if (++_appendCount % 200 == 0)
                TrimOldFiles();

            return OperationResult.CreateSuccessResult("已写入离线缓存：" + Path.GetFileName(path));
        }

        /// <summary>
        /// 还没重放的文件，按时间升序（最老的在前）。
        /// 注意：当天的文件也在列表里，它正在被写，重放时要跳过它。
        /// </summary>
        public string[] GetPendingFiles()
        {
            if (!System.IO.Directory.Exists(_dir))
                return new string[0];

            string[] files = System.IO.Directory.GetFiles(_dir, FilePrefix + "*" + FileExtension);

            // 文件名 spool_20261128.csv 里带日期，字典序就是时间序
            Array.Sort(files, StringComparer.Ordinal);
            return files;
        }

        /// <summary>重放成功后删文件。删不掉也不算大事，下次会重复重放，靠唯一索引挡重复。</summary>
        public OperationResult Remove(string filePath)
        {
            try
            {
                if (File.Exists(filePath))
                    File.Delete(filePath);

                return OperationResult.CreateSuccessResult("已清理离线缓存：" + Path.GetFileName(filePath));
            }
            catch (Exception ex)
            {
                if (_log != null)
                    _log.Warn("离线缓存清理失败：" + Path.GetFileName(filePath) + "，" + ex.Message);

                return OperationResult.CreateFailResult("离线缓存清理失败：" + ex.Message, ex);
            }
        }

        /// <summary>
        /// 删掉超过保留天数的缓存文件。数据库要是坏了一周没人管，缓存能把硬盘写满，
        /// 到时候整个软件都跑不起来 —— 宁可丢老数据，也不能让程序起不来。
        /// 每次删除都会记 Warn，出争议时这条日志就是证据。
        /// </summary>
        public int TrimOldFiles(int keepDays = 7)
        {
            int deleted = 0;

            try
            {
                if (!System.IO.Directory.Exists(_dir))
                    return 0;

                string current = GetCurrentFile();
                DateTime cutoff = DateTime.Today.AddDays(-keepDays);

                foreach (string file in GetPendingFiles())
                {
                    // 今天正在写的这个绝不能删
                    if (string.Equals(file, current, StringComparison.OrdinalIgnoreCase))
                        continue;

                    // 用最后写入时间判断，不解析文件名，文件名规则以后改了也不会误删
                    if (File.GetLastWriteTime(file) >= cutoff)
                        continue;

                    File.Delete(file);
                    deleted++;

                    if (_log != null)
                        _log.Warn("离线缓存超过 " + keepDays + " 天未重放，已丢弃：" + Path.GetFileName(file)
                                  + "（数据可能缺失，请检查数据库连接）");
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                    _log.Warn("离线缓存清理异常：" + ex.Message);
            }

            return deleted;
        }

        /// <summary>今天的缓存文件完整路径。</summary>
        public string GetCurrentFile()
        {
            string name = FilePrefix
                          + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                          + FileExtension;

            return Path.Combine(_dir, name);
        }

        /// <summary>把一条记录拼成一行文本（不含列名）。</summary>
        private static string BuildLine(MeasureInfo info)
        {
            StringBuilder sb = new StringBuilder(128);

            sb.Append(Escape(info.WorkpieceId)).Append('|');
            sb.Append(info.IsOk ? "OK" : "NG").Append('|');
            sb.Append(FormatDecimal(info.DiameterMm)).Append('|');
            sb.Append(FormatDecimal(info.RowCenter)).Append('|');
            sb.Append(FormatDecimal(info.ColCenter)).Append('|');

            // 统一 UTC + 固定格式：InvariantCulture 保证换了系统区域设置也不会变成 12:05:03 下午
            sb.Append(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));

            sb.Append("\r\n");
            return sb.ToString();
        }

        /// <summary>数值固定 4 位小数。NaN / Infinity 落库本来就会炸，这里先写成空串（= NULL）。</summary>
        private static string FormatDecimal(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return string.Empty;

            return value.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 分隔符和换行会把一条记录拆成两条，必须清掉。
        /// 工件号/图片路径一般不含这些，属于防御性处理。
        /// </summary>
        private static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;

            return value.Replace('|', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }
    }
}
