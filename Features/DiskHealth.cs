// Стан фізичних дисків: журнал SMART/Health для NVMe, атрибути SMART для ATA/SATA і дані Windows (MSFT_PhysicalDisk).
// Лише запити на читання: жодних команд запису, оновлення прошивки чи специфічних для виробника команд.

using System;
using System.Collections.Generic;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace DiskUsage
{
    enum HealthLevel { Unknown, Good, Warning, Bad }

    /// <summary>Стан одного фізичного диска. Невідомі значення — null.</summary>
    sealed class HealthInfo
    {
        public int DiskNumber = -1;             // номер \\.\PhysicalDriveN
        public string Model = "";
        public HealthLevel Level = HealthLevel.Unknown;
        public string Summary = "невідомо";     // «Добре», «Увага: …», «Погано: …», «невідомо»

        public int? TemperatureC, PercentUsed, AvailableSpare;
        public long? PowerOnHours, PowerCycles, UnsafeShutdowns, MediaErrors, ReallocatedSectors, PendingSectors;
        public long? DataReadBytes, DataWrittenBytes;

        public string Source = "";              // звідки дані: «NVMe SMART log», «ATA SMART», «Windows (MSFT_PhysicalDisk)», через « + »
        public string Note = "";                // чому частина даних недоступна
        public List<KeyValuePair<string, string>> Details = new List<KeyValuePair<string, string>>();
    }

    /// <summary>Читання стану дисків під томом. Не кидає винятків; можна викликати з фонового потоку.</summary>
    static class DiskHealth
    {
        const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
        const uint FILE_SHARE_ALL = Native.FILE_SHARE_ALL, OPEN_EXISTING = Native.OPEN_EXISTING;

        const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x560000;
        const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x2D1400;
        const uint IOCTL_STORAGE_PREDICT_FAILURE = 0x2D1100;
        const uint SMART_RCV_DRIVE_DATA = 0x7C088;

        const int StorageDeviceProperty = 0, StorageAdapterProtocolSpecificProperty = 49,
                  StorageDeviceSeekPenaltyProperty = 7, StorageDeviceProtocolSpecificProperty = 50, StorageDeviceTemperatureProperty = 55;
        const int ProtocolTypeNvme = 3, NVMeDataTypeLogPage = 2, NvmeLogSmartHealth = 0x02, NvmeLogSize = 512;
        const int BusTypeAta = 3, BusTypeRaid = 8, BusTypeSata = 11, BusTypeNvme = 17;
        const int ERROR_ACCESS_DENIED = 5;

        const int WmiTimeoutMs = 3000;

        // ───────────── Публічний вхід ─────────────

        /// <summary>Стан кожного фізичного диска, на якому лежить том driveRoot (напр. «C:\»).
        /// Порожній список — у тома немає локального фізичного диска (мережевий, хмарний, віртуальний диск програми).</summary>
        public static List<HealthInfo> Query(string driveRoot)
        {
            var list = new List<HealthInfo>();
            try
            {
                string error;
                List<int> disks = PhysicalDiskNumbers(driveRoot, out error);
                if (disks == null)
                {
                    if (error == null) return list;   // фізичного диска немає
                    var unknown = new HealthInfo();
                    unknown.Note = error;
                    Finish(unknown);
                    list.Add(unknown);
                    return list;
                }
                bool admin = IsAdmin();
                Dictionary<int, WmiDisk> wmi = QueryWmi(disks, WmiTimeoutMs);
                foreach (int n in disks)
                {
                    HealthInfo info;
                    try
                    {
                        WmiDisk w;
                        if (wmi == null || !wmi.TryGetValue(n, out w)) w = null;
                        info = QueryDisk(n, admin, w, wmi == null);
                    }
                    catch (Exception ex)
                    {
                        info = new HealthInfo();
                        info.DiskNumber = n;
                        info.Note = "Помилка читання стану: " + ex.Message;
                        Finish(info);
                    }
                    list.Add(info);
                }
            }
            catch (Exception ex)
            {
                var info = new HealthInfo();
                info.Note = "Помилка читання стану: " + ex.Message;
                Finish(info);
                list.Clear();
                list.Add(info);
            }
            return list;
        }

        /// <summary>Номери фізичних дисків під томом. null і error == null — фізичного диска немає; null і error — не вдалося дізнатися.</summary>
        public static List<int> PhysicalDiskNumbers(string driveRoot, out string error)
        {
            error = null;
            string device = Storage.VolumeDevice(driveRoot);
            if (device == null) return null;                      // не локальний том (мережевий, Google Drive тощо)
            using (var h = Native.CreateFileW(device, 0, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) { error = "Не вдалося відкрити том (код " + Marshal.GetLastWin32Error() + ")."; return null; }
                // VOLUME_DISK_EXTENTS: NumberOfDiskExtents @0, DISK_EXTENT[] @8 по 24 байти (DiskNumber @0)
                var output = new byte[8 + 24 * 32];
                int returned;
                if (!Storage.DeviceIoControl(h, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, null, 0, output, output.Length, out returned, IntPtr.Zero))
                    return null;                                  // том не лежить на дисках (віртуальна ФС) — фізичного диска немає
                int count = BitConverter.ToInt32(output, 0);
                var result = new List<int>();
                for (int i = 0; i < count && 8 + 24 * (i + 1) <= returned; i++)
                {
                    int n = BitConverter.ToInt32(output, 8 + 24 * i);
                    // Віртуальні томи (напр. Google Drive) повертають фіктивний екстент «диск 0, довжина 0» — пропускаємо
                    if (BitConverter.ToInt64(output, 8 + 24 * i + 16) <= 0) continue;
                    if (!result.Contains(n)) result.Add(n);
                }
                return result.Count > 0 ? result : null;
            }
        }

        // ───────────── Один диск ─────────────

        sealed class Facts
        {
            public int Bus = -1;
            public byte[] NvmeLog;                 // журнал 0x02 (512 байт)
            public string NvmeError;
            public List<AtaAttr> Ata;              // атрибути SMART ATA
            public string AtaSource;
            public string AtaError;
            public bool? PredictFailure;
            public bool? Ssd;                      // немає штрафу на позиціонування (IncursSeekPenalty = 0); null — невідомо
            public int? TempWarning, TempCritical;
        }

        struct AtaAttr { public int Id, Current, Worst, Threshold; public long Raw; }

        static HealthInfo QueryDisk(int n, bool admin, WmiDisk w, bool wmiTimedOut)
        {
            var info = new HealthInfo();
            info.DiskNumber = n;
            var f = new Facts();
            var notes = new List<string>();
            string path = @"\\.\PhysicalDrive" + n;

            // Доступ 0: властивості пристрою, температура й журнали NVMe читаються без прав адміністратора
            using (var h = Native.CreateFileW(path, 0, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) notes.Add("Не вдалося відкрити диск (код " + Marshal.GetLastWin32Error() + ").");
                else
                {
                    byte[] d = QueryProperty(h, StorageDeviceProperty, 0, null, 1024);
                    if (d != null)
                    {
                        f.Bus = BitConverter.ToInt32(d, 28);
                        info.Model = (DescriptorString(d, 12) + " " + DescriptorString(d, 16)).Trim();
                    }
                    byte[] sp = QueryProperty(h, StorageDeviceSeekPenaltyProperty, 0, null, 12);   // DEVICE_SEEK_PENALTY_DESCRIPTOR
                    if (sp != null) f.Ssd = sp[8] == 0;
                    ReadTemperature(h, info, f);
                    f.NvmeLog = ReadNvmeSmart(h, out f.NvmeError);
                    if (f.NvmeLog == null && !LooksNvme(f, info)) ReadPredictFailure(h, f);
                }
            }

            // ATA SMART через SMART_RCV_DRIVE_DATA: дескриптор із GENERIC_READ|GENERIC_WRITE (лише права для IOCTL,
            // запис на диск не виконується), тож потрібні права адміністратора. NVMe цим шляхом не опитуємо.
            if (f.NvmeLog == null && !LooksNvme(f, info) && f.Ata == null)
            {
                using (var h = Native.CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid)
                        f.AtaError = Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED
                            ? "Атрибути SMART: потрібні права адміністратора." : "Атрибути SMART: не вдалося відкрити диск.";
                    else ReadAtaSmart(h, n, f);
                }
            }

            if (w != null && string.IsNullOrEmpty(info.Model)) info.Model = w.FriendlyName ?? "";
            if (w != null && !string.IsNullOrEmpty(w.FriendlyName) && info.Model.IndexOf(w.FriendlyName, StringComparison.OrdinalIgnoreCase) < 0
                && w.FriendlyName.IndexOf(info.Model, StringComparison.OrdinalIgnoreCase) < 0)
                info.Model = w.FriendlyName;

            var sources = new List<string>();
            if (f.NvmeLog != null) { ApplyNvme(info, f.NvmeLog); sources.Add("NVMe SMART log"); }
            else if (f.Ata != null) { ApplyAta(info, f.Ata, f.Ssd); sources.Add(f.AtaSource); }
            if (w != null) { ApplyWmi(info, w); sources.Add("Windows (MSFT_PhysicalDisk)"); }
            info.Source = string.Join(" + ", sources.ToArray());

            // Пояснення, чого бракує
            bool raidVolume = info.Model.IndexOf("RAID", StringComparison.OrdinalIgnoreCase) >= 0
                              && info.Model.IndexOf("NVMe", StringComparison.OrdinalIgnoreCase) < 0;
            if (f.NvmeLog == null && f.Ata == null)
            {
                if (raidVolume)
                    notes.Add("Це логічний том RAID-контролера: SMART окремих дисків масиву Windows не передає. Стан дисків масиву дивіться в утиліті контролера (напр. Intel RST / Optane Memory and Storage Management).");
                else if (LooksNvme(f, info))
                    notes.Add(f.Bus == BusTypeRaid
                        ? "Журнал NVMe недоступний: диск підключено через RAID-контролер (напр. Intel RST/VMD), драйвер якого не передає запити до NVMe."
                        : "Журнал NVMe недоступний" + (f.NvmeError != null ? " (" + f.NvmeError + ")" : "") + ".");
                else if (f.AtaError != null) notes.Add(f.AtaError);
            }
            if (w == null)
                notes.Add(wmiTimedOut ? "Windows (MSFT_PhysicalDisk) не відповів вчасно." : "Windows (MSFT_PhysicalDisk) не повернув даних про диск.");
            else if (w.ReliabilityError != null && (f.NvmeLog == null && f.Ata == null))
                notes.Add(!admin && w.ReliabilityError.IndexOf("адміністратора", StringComparison.Ordinal) < 0
                    ? w.ReliabilityError.TrimEnd('.') + " (можливо, потрібні права адміністратора)." : w.ReliabilityError);
            info.Note = string.Join(" ", notes.ToArray());

            Evaluate(info, f, w);
            BuildDetails(info, f, w, admin);
            return info;
        }

        static bool LooksNvme(Facts f, HealthInfo info)
        {
            return f.Bus == BusTypeNvme || info.Model.IndexOf("NVMe", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // ───────────── IOCTL ─────────────

        static byte[] QueryProperty(SafeFileHandle h, int propertyId, int queryType, byte[] additional, int outSize)
        {
            int addLen = additional == null ? 0 : additional.Length;
            var query = new byte[Math.Max(12, 8 + addLen)];        // STORAGE_PROPERTY_QUERY
            BitConverter.GetBytes(propertyId).CopyTo(query, 0);
            BitConverter.GetBytes(queryType).CopyTo(query, 4);
            if (additional != null) Buffer.BlockCopy(additional, 0, query, 8, addLen);
            var result = new byte[outSize];
            int returned;
            return Storage.DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, query, query.Length, result, outSize, out returned, IntPtr.Zero)
                ? result : null;
        }

        static string DescriptorString(byte[] d, int offsetField)
        {
            int off = BitConverter.ToInt32(d, offsetField);
            if (off <= 0 || off >= d.Length) return "";
            int end = off;
            while (end < d.Length && d[end] != 0) end++;
            return Encoding.ASCII.GetString(d, off, end - off).Trim();
        }

        /// <summary>Журнал NVMe 0x02 (SMART / Health Information) через IOCTL_STORAGE_QUERY_PROPERTY — стандартний запит Get Log Page.</summary>
        static byte[] ReadNvmeSmart(SafeFileHandle h, out string error)
        {
            error = null;
            // STORAGE_PROTOCOL_SPECIFIC_DATA (40 байт) + місце під журнал
            var spec = new byte[40 + NvmeLogSize];
            BitConverter.GetBytes(ProtocolTypeNvme).CopyTo(spec, 0);
            BitConverter.GetBytes(NVMeDataTypeLogPage).CopyTo(spec, 4);
            BitConverter.GetBytes(NvmeLogSmartHealth).CopyTo(spec, 8);    // ProtocolDataRequestValue
            BitConverter.GetBytes(0xFFFFFFFF).CopyTo(spec, 12);           // SubValue: NSID = усі простори імен (контролер)
            BitConverter.GetBytes(40).CopyTo(spec, 16);                   // ProtocolDataOffset
            BitConverter.GetBytes(NvmeLogSize).CopyTo(spec, 20);          // ProtocolDataLength
            int[] props = { StorageDeviceProtocolSpecificProperty, StorageAdapterProtocolSpecificProperty };
            int lastError = 0;
            for (int pass = 0; pass < 2; pass++)
            {
                if (pass == 1) BitConverter.GetBytes(0).CopyTo(spec, 12); // деякі драйвери хочуть NSID 0
                foreach (int prop in props)
                {
                    byte[] r = QueryProperty(h, prop, 0, spec, 8 + spec.Length);
                    if (r == null) { lastError = Marshal.GetLastWin32Error(); continue; }
                    // STORAGE_PROTOCOL_DATA_DESCRIPTOR: Version @0, Size @4, STORAGE_PROTOCOL_SPECIFIC_DATA @8
                    int offset = BitConverter.ToInt32(r, 8 + 16), length = BitConverter.ToInt32(r, 8 + 20);
                    if (offset <= 0 || length < NvmeLogSize || 8 + offset + NvmeLogSize > r.Length) continue;
                    var log = new byte[NvmeLogSize];
                    Buffer.BlockCopy(r, 8 + offset, log, 0, NvmeLogSize);
                    // Порожній журнал (усі нулі, температура 0 K) — драйвер не передав запит
                    if (BitConverter.ToUInt16(log, 1) == 0) continue;
                    return log;
                }
            }
            error = lastError == 0 ? "драйвер повернув порожні дані" : "код " + lastError;
            return null;
        }

        static void ReadTemperature(SafeFileHandle h, HealthInfo info, Facts f)
        {
            // STORAGE_TEMPERATURE_DATA_DESCRIPTOR: Critical @8, Warning @10, InfoCount @12, TemperatureInfo[] @24 (16 байт, Temperature @2)
            byte[] t = QueryProperty(h, StorageDeviceTemperatureProperty, 0, null, 24 + 16 * 8);
            if (t == null) return;
            int count = BitConverter.ToUInt16(t, 12);
            short crit = BitConverter.ToInt16(t, 8), warn = BitConverter.ToInt16(t, 10);
            if (crit > 0 && crit < 200) f.TempCritical = crit;
            if (warn > 0 && warn < 200) f.TempWarning = warn;
            if (count > 0)
            {
                short c = BitConverter.ToInt16(t, 24 + 2);
                if (c > -60 && c < 200 && c != 0) info.TemperatureC = c;
            }
        }

        static void ReadPredictFailure(SafeFileHandle h, Facts f)
        {
            // STORAGE_PREDICT_FAILURE: PredictFailure @0, VendorSpecific[512] @4 (для ATA — блок атрибутів SMART)
            var output = new byte[4 + 512];
            int returned;
            if (!Storage.DeviceIoControl(h, IOCTL_STORAGE_PREDICT_FAILURE, null, 0, output, output.Length, out returned, IntPtr.Zero)) return;
            f.PredictFailure = BitConverter.ToInt32(output, 0) != 0;
            if (returned >= 4 + 362 && (f.Bus == BusTypeAta || f.Bus == BusTypeSata))
            {
                var data = new byte[512];
                Buffer.BlockCopy(output, 4, data, 0, 512);
                var attrs = ParseAtaAttributes(data, null);
                if (attrs != null) { f.Ata = attrs; f.AtaSource = "ATA SMART (через Windows)"; }
            }
        }

        static void ReadAtaSmart(SafeFileHandle h, int n, Facts f)
        {
            byte[] values = SmartCommand(h, n, 0xD0);           // SMART READ DATA
            if (values == null)
            {
                f.AtaError = "Атрибути SMART: диск або контролер не відповів на запит (код " + Marshal.GetLastWin32Error() + ").";
                return;
            }
            byte[] thresholds = SmartCommand(h, n, 0xD1);       // SMART READ THRESHOLDS
            var attrs = ParseAtaAttributes(values, thresholds);
            if (attrs == null) { f.AtaError = "Атрибути SMART: диск повернув порожні дані."; return; }
            f.Ata = attrs; f.AtaSource = "ATA SMART"; f.AtaError = null;
        }

        /// <summary>Команда SMART B0h із підкомандою читання (D0h/D1h). Повертає 512 байт даних або null.</summary>
        static byte[] SmartCommand(SafeFileHandle h, int n, byte feature)
        {
            // SENDCMDINPARAMS (pack 1): cBufferSize @0, IDEREGS @4 (8 байт), bDriveNumber @12, … bBuffer @32
            var input = new byte[33];
            BitConverter.GetBytes(512).CopyTo(input, 0);
            input[4] = feature;      // bFeaturesReg
            input[5] = 1;            // bSectorCountReg
            input[6] = 1;            // bSectorNumberReg
            input[7] = 0x4F;         // bCylLowReg
            input[8] = 0xC2;         // bCylHighReg
            input[9] = (byte)(0xA0 | ((n & 1) << 4));
            input[10] = 0xB0;        // bCommandReg = SMART
            input[12] = (byte)n;
            // SENDCMDOUTPARAMS: cBufferSize @0, DRIVERSTATUS @4 (12 байт), bBuffer @16
            var output = new byte[16 + 512];
            int returned;
            if (!Storage.DeviceIoControl(h, SMART_RCV_DRIVE_DATA, input, input.Length, output, output.Length, out returned, IntPtr.Zero)) return null;
            if (output[4] != 0 || returned < 16 + 362) return null;   // bDriverError
            var data = new byte[512];
            Buffer.BlockCopy(output, 16, data, 0, 512);
            return data;
        }

        /// <summary>30 записів по 12 байт з офсету 2: Id, Flags(2), Current, Worst, Raw(6), Reserved.</summary>
        static List<AtaAttr> ParseAtaAttributes(byte[] data, byte[] thresholds)
        {
            var list = new List<AtaAttr>();
            for (int i = 0; i < 30; i++)
            {
                int o = 2 + 12 * i;
                int id = data[o];
                if (id == 0) continue;
                var a = new AtaAttr();
                a.Id = id; a.Current = data[o + 3]; a.Worst = data[o + 4];
                long raw = 0;
                for (int b = 5; b >= 0; b--) raw = (raw << 8) | data[o + 5 + b];
                a.Raw = raw;
                if (thresholds != null)
                    for (int j = 0; j < 30; j++)
                        if (thresholds[2 + 12 * j] == id) { a.Threshold = thresholds[2 + 12 * j + 1]; break; }
                list.Add(a);
            }
            return list.Count > 0 ? list : null;
        }

        // ───────────── Розбір ─────────────

        static void ApplyNvme(HealthInfo info, byte[] log)
        {
            int kelvin = BitConverter.ToUInt16(log, 1);
            if (kelvin > 200) info.TemperatureC = kelvin - 273;
            info.AvailableSpare = log[3];
            info.PercentUsed = log[5];
            long? read = Counter(log, 32), written = Counter(log, 48);
            info.DataReadBytes = Mul(read, 512000);
            info.DataWrittenBytes = Mul(written, 512000);
            info.PowerCycles = Counter(log, 112);
            info.PowerOnHours = Counter(log, 128);
            info.UnsafeShutdowns = Counter(log, 144);
            info.MediaErrors = Counter(log, 160);
        }

        /// <summary>128-бітний лічильник NVMe; null, якщо не вміщається в long.</summary>
        static long? Counter(byte[] log, int offset)
        {
            for (int i = 8; i < 16; i++) if (log[offset + i] != 0) return null;
            ulong v = BitConverter.ToUInt64(log, offset);
            return v > long.MaxValue ? (long?)null : (long)v;
        }

        static long? Mul(long? v, long k)
        {
            if (v == null) return null;
            if (v.Value > long.MaxValue / k) return null;
            return v.Value * k;
        }

        static AtaAttr? Find(List<AtaAttr> attrs, int id)
        {
            foreach (var a in attrs) if (a.Id == id) return a;
            return null;
        }

        static void ApplyAta(HealthInfo info, List<AtaAttr> attrs, bool? ssd)
        {
            AtaAttr? a;
            if ((a = Find(attrs, 5)) != null) info.ReallocatedSectors = a.Value.Raw & 0xFFFFFFFF;
            if ((a = Find(attrs, 9)) != null) info.PowerOnHours = a.Value.Raw & 0xFFFFFFFF;
            if ((a = Find(attrs, 12)) != null) info.PowerCycles = a.Value.Raw & 0xFFFFFFFF;
            if ((a = Find(attrs, 197)) != null) info.PendingSectors = a.Value.Raw & 0xFFFFFFFF;
            if ((a = Find(attrs, 187)) != null) info.MediaErrors = a.Value.Raw & 0xFFFF;               // Reported Uncorrectable Errors
            if ((a = Find(attrs, 192)) != null) info.UnsafeShutdowns = a.Value.Raw & 0xFFFFFFFF;       // Power-off Retract Count
            else if ((a = Find(attrs, 174)) != null) info.UnsafeShutdowns = a.Value.Raw & 0xFFFFFFFF;  // Unexpected Power Loss (SSD)
            if (info.TemperatureC == null)
            {
                if ((a = Find(attrs, 194)) == null) a = Find(attrs, 190);
                if (a != null) { int t = (int)(a.Value.Raw & 0xFF); if (t > 0 && t < 120) info.TemperatureC = t; }
            }
            // Знос SSD: 231 (SSD Life Left) або 233 (Media Wearout Indicator) — нормалізоване значення = залишок ресурсу у %.
            // У деяких HDD (Seagate) атрибут 231 — температура, тому 231 беремо лише коли диск точно SSD,
            // а 233 — коли диск не є точно HDD; значення поза 1–100 відкидаємо й пробуємо наступний атрибут.
            int left = 0;
            if (ssd == true && (a = Find(attrs, 231)) != null && a.Value.Current > 0 && a.Value.Current <= 100) left = a.Value.Current;
            else if (ssd != false && (a = Find(attrs, 233)) != null && a.Value.Current > 0 && a.Value.Current <= 100) left = a.Value.Current;
            if (left > 0) info.PercentUsed = 100 - left;
            // Записано / прочитано: 241/242 у більшості SSD рахуються в LBA по 512 байт
            if ((a = Find(attrs, 241)) != null) info.DataWrittenBytes = Mul(a.Value.Raw, 512);
            if ((a = Find(attrs, 242)) != null) info.DataReadBytes = Mul(a.Value.Raw, 512);
        }

        static void ApplyWmi(HealthInfo info, WmiDisk w)
        {
            if (info.TemperatureC == null && w.Temperature != null && w.Temperature.Value > 0) info.TemperatureC = w.Temperature;
            if (info.PercentUsed == null && w.Wear != null) info.PercentUsed = w.Wear;
            if (info.PowerOnHours == null && w.PowerOnHours != null) info.PowerOnHours = w.PowerOnHours;
            if (info.PowerCycles == null && w.StartStopCycles != null) info.PowerCycles = w.StartStopCycles;
            if (info.MediaErrors == null && w.ReadErrorsUncorrected != null) info.MediaErrors = w.ReadErrorsUncorrected;
        }

        // ───────────── Оцінка ─────────────

        static void Evaluate(HealthInfo info, Facts f, WmiDisk w)
        {
            var bad = new List<string>();
            var warn = new List<string>();
            bool anyData = false;

            if (f.NvmeLog != null)
            {
                anyData = true;
                int cw = f.NvmeLog[0];
                if ((cw & 0x01) != 0) bad.Add("резервна ємність нижче порогу");
                if ((cw & 0x02) != 0) warn.Add("температура поза допустимими межами");
                if ((cw & 0x04) != 0) bad.Add("надійність знижено через помилки носія");
                if ((cw & 0x08) != 0) bad.Add("диск перейшов у режим лише читання");
                if ((cw & 0x10) != 0) bad.Add("збій резервного живлення кешу");
                if ((cw & 0x20) != 0) bad.Add("постійна пам’ять у режимі лише читання");
                if (info.MediaErrors > 0) warn.Add("помилки цілісності даних: " + Display.Num(info.MediaErrors.Value));
            }
            if (f.Ata != null)
            {
                anyData = true;
                foreach (var a in f.Ata)
                    if (a.Threshold > 0 && a.Threshold < 0xFE && a.Current <= a.Threshold)
                        bad.Add("атрибут SMART " + a.Id + " (" + AtaName(a.Id) + ") досяг порогу");
                if (info.ReallocatedSectors > 0) warn.Add("перепризначені сектори: " + Display.Num(info.ReallocatedSectors.Value));
                if (info.PendingSectors > 0) warn.Add("нестабільні сектори: " + Display.Num(info.PendingSectors.Value));
                AtaAttr? u = Find(f.Ata, 198);
                if (u != null && (u.Value.Raw & 0xFFFFFFFF) > 0) warn.Add("невиправні сектори: " + Display.Num(u.Value.Raw & 0xFFFFFFFF));
            }
            if (f.PredictFailure == true) bad.Add("диск прогнозує власну відмову (SMART)");
            if (f.PredictFailure != null) anyData = true;

            if (info.PercentUsed >= 100) bad.Add("ресурс записів вичерпано (" + info.PercentUsed + "%)");
            else if (info.PercentUsed >= 90) warn.Add("ресурс записів майже вичерпано (" + info.PercentUsed + "%)");

            if (info.TemperatureC != null)
            {
                if (f.TempCritical != null && info.TemperatureC >= f.TempCritical) bad.Add("критична температура " + info.TemperatureC + " °C");
                else if (f.TempWarning != null && info.TemperatureC >= f.TempWarning) warn.Add("висока температура " + info.TemperatureC + " °C");
            }

            if (w != null)
            {
                if (w.HealthStatus == 2) bad.Add("Windows позначає диск як несправний");
                else if (w.HealthStatus == 1) warn.Add("Windows попереджає про стан диска");
                if (w.HealthStatus == 0 || w.HealthStatus == 1 || w.HealthStatus == 2) anyData = true;
                string op = OperationalProblem(w.OperationalStatus);
                if (op != null) warn.Add("Windows: " + op);
            }

            // Без жодного джерела стан невідомий навіть якщо щось прочитали (температура)
            if (bad.Count > 0) { info.Level = HealthLevel.Bad; info.Summary = "Погано: " + string.Join("; ", Dedup(bad, warn)); }
            else if (warn.Count > 0) { info.Level = HealthLevel.Warning; info.Summary = "Увага: " + string.Join("; ", warn.ToArray()); }
            else if (anyData) { info.Level = HealthLevel.Good; info.Summary = "Добре"; }
            else { info.Level = HealthLevel.Unknown; info.Summary = "невідомо"; }
        }

        static string[] Dedup(List<string> bad, List<string> warn)
        {
            var all = new List<string>(bad);
            foreach (var s in warn) if (!all.Contains(s)) all.Add(s);
            return all.ToArray();
        }

        /// <summary>Тривожні значення MSFT_PhysicalDisk.OperationalStatus; null — усе гаразд або невідомо.</summary>
        static string OperationalProblem(ushort[] status)
        {
            if (status == null) return null;
            var parts = new List<string>();
            foreach (ushort s in status)
            {
                switch (s)
                {
                    case 3: parts.Add("знижена продуктивність"); break;
                    case 5: parts.Add("прогнозується відмова"); break;
                    case 6: parts.Add("помилка"); break;
                    case 7: parts.Add("неусувна помилка"); break;
                    case 10: parts.Add("зупинено"); break;
                    case 13: parts.Add("втрачено зв’язок"); break;
                    case 0xD00C: parts.Add("потребує перевірки"); break;      // Transient Error / Incomplete
                    case 0xD012: parts.Add("ресурс майже вичерпано"); break;   // Threshold Exceeded
                }
            }
            return parts.Count > 0 ? string.Join(", ", parts.ToArray()) : null;
        }

        static void Finish(HealthInfo info)
        {
            info.Level = HealthLevel.Unknown;
            info.Summary = "невідомо";
            info.Details.Clear();
            if (info.DiskNumber >= 0) Add(info, "Фізичний диск", "№ " + info.DiskNumber);
            Add(info, "Стан", info.Summary);
            if (!string.IsNullOrEmpty(info.Note)) Add(info, "Примітка", info.Note);
        }

        // ───────────── Подробиці ─────────────

        static void BuildDetails(HealthInfo info, Facts f, WmiDisk w, bool admin)
        {
            Add(info, "Фізичний диск", "№ " + info.DiskNumber);
            if (!string.IsNullOrEmpty(info.Model)) Add(info, "Модель", info.Model);
            if (w != null && !string.IsNullOrEmpty(w.SerialNumber)) Add(info, "Серійний номер", w.SerialNumber);
            if (w != null && !string.IsNullOrEmpty(w.FirmwareVersion)) Add(info, "Прошивка", w.FirmwareVersion);
            if (w != null && w.Size > 0) Add(info, "Ємність", Display.Size(w.Size));
            Add(info, "Шина", BusName(f.Bus));
            Add(info, "Стан", info.Summary);
            Add(info, "Джерело даних", string.IsNullOrEmpty(info.Source) ? "немає" : info.Source);

            if (info.TemperatureC != null)
            {
                string t = info.TemperatureC + " °C";
                if (f.TempWarning != null || f.TempCritical != null)
                    t += " (поріг попередження " + (f.TempWarning != null ? f.TempWarning + " °C" : "—")
                       + ", критичний " + (f.TempCritical != null ? f.TempCritical + " °C" : "—") + ")";
                Add(info, "Температура", t);
            }
            if (info.PercentUsed != null) Add(info, "Використано ресурсу записів", info.PercentUsed + "%");
            if (info.AvailableSpare != null)
                Add(info, "Резервна ємність", info.AvailableSpare + "%" + (f.NvmeLog != null ? " (поріг " + f.NvmeLog[4] + "%)" : ""));
            if (f.NvmeLog != null) Add(info, "Критичні попередження", f.NvmeLog[0] == 0 ? "немає" : "0x" + f.NvmeLog[0].ToString("X2"));
            if (info.PowerOnHours != null)
                Add(info, "Напрацювання", Display.Num(info.PowerOnHours.Value) + " год (≈ " + (info.PowerOnHours.Value / 24.0 / 365.25).ToString("0.0") + " р.)");
            if (info.PowerCycles != null) Add(info, "Кількість увімкнень", Display.Num(info.PowerCycles.Value));
            if (info.UnsafeShutdowns != null)
                Add(info, f.NvmeLog != null ? "Аварійні вимкнення" : "Аварійні вимкнення / паркування", Display.Num(info.UnsafeShutdowns.Value));
            if (info.MediaErrors != null)
                Add(info, f.NvmeLog != null ? "Помилки цілісності даних" : "Невиправні помилки читання", Display.Num(info.MediaErrors.Value));
            if (f.NvmeLog != null)
            {
                long? errLog = Counter(f.NvmeLog, 176);
                if (errLog != null) Add(info, "Записів у журналі помилок", Display.Num(errLog.Value));
                uint warnMin = BitConverter.ToUInt32(f.NvmeLog, 192), critMin = BitConverter.ToUInt32(f.NvmeLog, 196);
                if (warnMin > 0 || critMin > 0)
                    Add(info, "Час у зоні перегріву", Display.Num(warnMin) + " хв (критичній — " + Display.Num(critMin) + " хв)");
            }
            if (info.ReallocatedSectors != null) Add(info, "Перепризначені сектори", Display.Num(info.ReallocatedSectors.Value));
            if (info.PendingSectors != null) Add(info, "Нестабільні сектори", Display.Num(info.PendingSectors.Value));
            if (info.DataReadBytes != null) Add(info, "Прочитано за весь час", Display.Size(info.DataReadBytes.Value));
            if (info.DataWrittenBytes != null) Add(info, "Записано за весь час", Display.Size(info.DataWrittenBytes.Value));
            if (f.PredictFailure != null) Add(info, "Прогноз відмови (SMART)", f.PredictFailure.Value ? "так" : "ні");

            if (w != null)
            {
                Add(info, "Стан у Windows", HealthStatusName(w.HealthStatus));
                if (w.OperationalStatus != null && w.OperationalStatus.Length > 0)
                {
                    var names = new List<string>();
                    foreach (ushort s in w.OperationalStatus) names.Add(OperationalName(s));
                    Add(info, "Робочий стан у Windows", string.Join(", ", names.ToArray()));
                }
                if (w.ReliabilityRead)
                {
                    if (w.ReadErrorsTotal != null) Add(info, "Помилки читання (Windows)", Display.Num(w.ReadErrorsTotal.Value)
                        + (w.ReadErrorsUncorrected != null ? ", невиправних " + Display.Num(w.ReadErrorsUncorrected.Value) : ""));
                    if (w.WriteErrorsTotal != null) Add(info, "Помилки запису (Windows)", Display.Num(w.WriteErrorsTotal.Value)
                        + (w.WriteErrorsUncorrected != null ? ", невиправних " + Display.Num(w.WriteErrorsUncorrected.Value) : ""));
                    if (w.TemperatureMax != null && w.TemperatureMax.Value > 0) Add(info, "Найвища температура (Windows)", w.TemperatureMax + " °C");
                    if (w.ReadLatencyMax != null) Add(info, "Найбільша затримка читання", Display.Num(w.ReadLatencyMax.Value) + " мс");
                    if (w.WriteLatencyMax != null) Add(info, "Найбільша затримка запису", Display.Num(w.WriteLatencyMax.Value) + " мс");
                }
            }
            if (f.Ata != null)
                foreach (var a in f.Ata)
                    Add(info, "SMART " + a.Id.ToString("D3") + " " + AtaName(a.Id),
                        "значення " + a.Current + ", найгірше " + a.Worst + (a.Threshold > 0 ? ", поріг " + a.Threshold : "") + ", сире " + a.Raw);
            Add(info, "Права адміністратора", admin ? "так" : "ні");
            if (!string.IsNullOrEmpty(info.Note)) Add(info, "Примітка", info.Note);
        }

        static void Add(HealthInfo info, string key, string value)
        {
            info.Details.Add(new KeyValuePair<string, string>(key, value));
        }

        static string BusName(int bus)
        {
            switch (bus)
            {
                case 1: return "SCSI";
                case 3: return "ATA";
                case 6: return "Fibre Channel";
                case 7: return "USB";
                case 8: return "RAID";
                case 10: return "SAS";
                case 11: return "SATA";
                case 12: return "SD";
                case 13: return "MMC";
                case 14: case 15: return "віртуальна";
                case 16: return "Storage Spaces";
                case 17: return "NVMe";
                case 18: return "SCM";
                case 19: return "UFS";
                case -1: return "невідомо";
                default: return "код " + bus;
            }
        }

        static string HealthStatusName(int? s)
        {
            switch (s ?? -1)
            {
                case 0: return "справний";
                case 1: return "попередження";
                case 2: return "несправний";
                default: return "невідомо";
            }
        }

        static string OperationalName(ushort s)
        {
            switch (s)
            {
                case 2: return "OK";
                case 3: return "знижена продуктивність";
                case 4: return "навантажений";
                case 5: return "прогнозується відмова";
                case 6: return "помилка";
                case 7: return "неусувна помилка";
                case 8: return "запускається";
                case 9: return "зупиняється";
                case 10: return "зупинено";
                case 11: return "обслуговується";
                case 13: return "втрачено зв’язок";
                case 15: return "неактивний";
                case 0xD010: return "в мережі";
                case 0xD011: return "не в мережі";
                case 0xD012: return "ресурс майже вичерпано";
                default: return "код " + s;
            }
        }

        static string AtaName(int id)
        {
            switch (id)
            {
                case 1: return "Помилки читання";
                case 3: return "Час розкручування";
                case 4: return "Запуски/зупинки шпинделя";
                case 5: return "Перепризначені сектори";
                case 7: return "Помилки позиціонування";
                case 9: return "Напрацювання, год";
                case 10: return "Повторні розкручування";
                case 12: return "Увімкнення";
                case 170: return "Резервні блоки";
                case 171: return "Збої програмування";
                case 172: return "Збої стирання";
                case 173: return "Вирівнювання зносу";
                case 174: return "Раптові втрати живлення";
                case 177: return "Вирівнювання зносу";
                case 181: return "Збої програмування";
                case 182: return "Збої стирання";
                case 183: return "Помилки інтерфейсу (пониження швидкості)";
                case 184: return "Наскрізні помилки";
                case 187: return "Невиправні помилки";
                case 188: return "Тайм-аути команд";
                case 189: return "Записи з великою висотою голівки";
                case 190: return "Температура повітря";
                case 191: return "Ударні навантаження";
                case 192: return "Аварійні паркування";
                case 193: return "Цикли завантаження/вивантаження";
                case 194: return "Температура";
                case 195: return "Виправлені апаратні помилки";
                case 196: return "Події перепризначення";
                case 197: return "Нестабільні сектори";
                case 198: return "Невиправні сектори";
                case 199: return "Помилки інтерфейсу UDMA CRC";
                case 200: return "Помилки запису";
                case 202: return "Використаний ресурс";
                case 231: return "Залишок ресурсу SSD";
                case 232: return "Доступний резерв";
                case 233: return "Індикатор зносу";
                case 241: return "Записано LBA";
                case 242: return "Прочитано LBA";
                default: return "атрибут виробника";
            }
        }

        // ───────────── WMI: root\Microsoft\Windows\Storage ─────────────

        sealed class WmiDisk
        {
            public string FriendlyName, SerialNumber, FirmwareVersion;
            public long Size;
            public int? HealthStatus;
            public ushort[] OperationalStatus;
            public bool ReliabilityRead;
            public string ReliabilityError;
            public int? Temperature, TemperatureMax, Wear;
            public long? PowerOnHours, StartStopCycles, ReadErrorsTotal, ReadErrorsUncorrected, WriteErrorsTotal, WriteErrorsUncorrected,
                         ReadLatencyMax, WriteLatencyMax;
        }

        /// <summary>Дані MSFT_PhysicalDisk (+ MSFT_StorageReliabilityCounter) для дисків; null — не вклалися в час.</summary>
        static Dictionary<int, WmiDisk> QueryWmi(List<int> disks, int timeoutMs)
        {
            var result = new Dictionary<int, WmiDisk>();
            var task = Task.Factory.StartNew(() =>
            {
                var local = new Dictionary<int, WmiDisk>();
                try
                {
                    var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
                    scope.Options.Timeout = TimeSpan.FromMilliseconds(timeoutMs);
                    scope.Connect();
                    foreach (int n in disks)
                    {
                        var q = new ObjectQuery("SELECT * FROM MSFT_PhysicalDisk WHERE DeviceId = '" + n + "'");
                        var options = new EnumerationOptions();
                        options.Timeout = TimeSpan.FromMilliseconds(timeoutMs);
                        using (var searcher = new ManagementObjectSearcher(scope, q, options))
                        using (var found = searcher.Get())
                            foreach (ManagementObject mo in found)
                            {
                                using (mo)
                                {
                                    var w = new WmiDisk();
                                    w.FriendlyName = Str(mo, "FriendlyName");
                                    w.SerialNumber = Str(mo, "SerialNumber");
                                    w.FirmwareVersion = Str(mo, "FirmwareVersion");
                                    w.Size = Long(mo, "Size") ?? 0;
                                    long? hs = Long(mo, "HealthStatus");
                                    w.HealthStatus = hs == null ? (int?)null : (int)hs.Value;
                                    try { w.OperationalStatus = mo["OperationalStatus"] as ushort[]; } catch { }
                                    ReadReliability(mo, w);
                                    local[n] = w;
                                }
                                break;
                            }
                    }
                }
                catch { }
                return local;
            });
            try
            {
                if (!task.Wait(timeoutMs)) return null;
                return task.Result;
            }
            catch { return result; }
        }

        static void ReadReliability(ManagementObject disk, WmiDisk w)
        {
            try
            {
                using (var related = disk.GetRelated("MSFT_StorageReliabilityCounter"))
                    foreach (ManagementObject r in related)
                    {
                        using (r)
                        {
                            w.ReliabilityRead = true;
                            w.Temperature = Int(r, "Temperature");
                            w.TemperatureMax = Int(r, "TemperatureMax");
                            w.Wear = Int(r, "Wear");
                            w.PowerOnHours = Long(r, "PowerOnHours");
                            w.StartStopCycles = Long(r, "StartStopCycleCount");
                            w.ReadErrorsTotal = Long(r, "ReadErrorsTotal");
                            w.ReadErrorsUncorrected = Long(r, "ReadErrorsUncorrected");
                            w.WriteErrorsTotal = Long(r, "WriteErrorsTotal");
                            w.WriteErrorsUncorrected = Long(r, "WriteErrorsUncorrected");
                            w.ReadLatencyMax = Long(r, "ReadLatencyMax");
                            w.WriteLatencyMax = Long(r, "WriteLatencyMax");
                        }
                        break;
                    }
                if (!w.ReliabilityRead) w.ReliabilityError = "Лічильники надійності Windows недоступні.";
            }
            catch (ManagementException ex)
            {
                w.ReliabilityError = ex.ErrorCode == ManagementStatus.AccessDenied
                    ? "Лічильники надійності Windows: потрібні права адміністратора."
                    : "Лічильники надійності Windows недоступні.";
            }
            catch (UnauthorizedAccessException)
            {
                w.ReliabilityError = "Лічильники надійності Windows: потрібні права адміністратора.";
            }
            catch (Exception)
            {
                w.ReliabilityError = "Лічильники надійності Windows недоступні.";
            }
        }

        static string Str(ManagementBaseObject mo, string name)
        {
            try { object v = mo[name]; return v == null ? null : v.ToString().Trim(); } catch { return null; }
        }

        static long? Long(ManagementBaseObject mo, string name)
        {
            try { object v = mo[name]; return v == null ? (long?)null : Convert.ToInt64(v); } catch { return null; }
        }

        static int? Int(ManagementBaseObject mo, string name)
        {
            long? v = Long(mo, name);
            return v == null || v.Value > int.MaxValue || v.Value < int.MinValue ? (int?)null : (int)v.Value;
        }

        static bool IsAdmin()
        {
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }
    }
}
