using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

internal sealed class MapReference
{
    public string Level;
    public string Group;
    public string Hash;
}

internal sealed class LevelScore
{
    public string Level;
    public string Group;
    public int Distance;
}

internal sealed class MatchResult
{
    public bool Identified;
    public string Level;
    public int Distance;
    public int Margin;
    public List<string> Alternatives;
}

internal sealed class MapInfo
{
    public string Generation;
    public string HudType;
    public string MapMin;
    public string MapMax;
    public string Key;
    public int HudNumber;
    public string View;
}

internal sealed class MapState
{
    public string Status;
    public string Map;
    public List<string> Alternatives;
    public string View;
    public int? Distance;
    public int? Margin;
    public string Generation;
    public string HudType;
    public string MapMin;
    public string MapMax;
    public long CheckedAt;
}

internal sealed class PollTracker
{
    public string CurrentKey;
    public string PreviousKeyImageHash;
    public string CurrentKeyLastImageHash;
    public string CurrentImageHash;
    public byte[] CurrentImageBytes;
    public bool HasUsableImage;
    public DateTime StaleImageSince;
    public DateTime NextImageFetch;
    public MapInfo Info;
}

internal static class AtdpMapHelper
{
    private const string Version = "1.0.0";
    private const int MaximumImageBytes = 64 * 1024 * 1024;
    private const int FixedPointBits = 22;
    private const int FixedPointOne = 1 << FixedPointBits;
    private static readonly int[] NibbleBits = MakeNibbleBits();
    private static readonly HashSet<string> UnknownHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private static readonly object StateLock = new object();
    private static MapState SharedState;
    private static string LastConsoleState;
    private static volatile bool Running = true;

    private static int Main(string[] args)
    {
        if (args.Length == 2 && String.Equals(args[0], "--hash", StringComparison.OrdinalIgnoreCase))
            return RunHashMode(args[1]);

        if (args.Length != 0)
        {
            Console.Error.WriteLine("Usage: AtdpMapHelper.exe [--hash <file or folder>]");
            return 2;
        }

        List<MapReference> references;
        try
        {
            references = LoadReferences(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "maps.txt"));
        }
        catch
        {
            Console.Error.WriteLine("Could not read maps.txt beside the program.");
            WaitBeforeClosing();
            return 1;
        }
        if (references.Count < 50)
        {
            Console.Error.WriteLine("maps.txt is damaged or incomplete. Please download the program again.");
            WaitBeforeClosing();
            return 1;
        }

        HttpListener listener = new HttpListener();
        listener.Prefixes.Add("http://localhost:8113/");
        try
        {
            listener.Start();
        }
        catch
        {
            Console.Error.WriteLine("Port 8113 could not be opened. The helper is probably already running, or another program uses that port.");
            listener.Close();
            WaitBeforeClosing();
            return 1;
        }

        Thread serverThread = new Thread(delegate() { ListenLoop(listener); });
        serverThread.IsBackground = true;
        serverThread.Start();

        Console.WriteLine("Atdp Map Helper is running. Press Ctrl+C to stop.");
        Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs eventArgs)
        {
            eventArgs.Cancel = true;
            Running = false;
        };

        PollTracker tracker = new PollTracker();
        DateTime nextPoll = DateTime.UtcNow;
        while (Running)
        {
            try
            {
                PollOnce(references, tracker);
            }
            catch
            {
                PublishState(MakeState("waiting", "", new List<string>(), "", null, null, tracker.Info));
            }

            nextPoll = nextPoll.AddSeconds(2.0);
            DateTime now = DateTime.UtcNow;
            if (nextPoll < now)
                nextPoll = now;
            int wait = (int)Math.Max(0.0, Math.Min(2000.0, (nextPoll - now).TotalMilliseconds));
            if (wait > 0)
                Thread.Sleep(wait);
        }

        try { listener.Stop(); }
        catch { }
        try { listener.Close(); }
        catch { }
        return 0;
    }

    // A double-clicked window would close before the message could be read.
    private static void WaitBeforeClosing()
    {
        if (Console.IsInputRedirected)
            return;
        Console.Error.WriteLine("Press Enter to close.");
        Console.ReadLine();
    }

    private static int RunHashMode(string target)
    {
        List<MapReference> references;
        try
        {
            references = LoadReferences(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "maps.txt"));
        }
        catch
        {
            Console.Error.WriteLine("Could not read maps.txt beside the program.");
            return 1;
        }

        List<string> files = new List<string>();
        try
        {
            if (Directory.Exists(target))
            {
                string[] found = Directory.GetFiles(target);
                Array.Sort(found, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < found.Length; i++)
                {
                    string name = Path.GetFileName(found[i]);
                    string extension = Path.GetExtension(found[i]).ToLowerInvariant();
                    if ((extension == ".png" || extension == ".jpg" || extension == ".jpeg" ||
                         extension == ".bmp" || extension == ".gif" || extension == ".tif" || extension == ".tiff") &&
                        name.IndexOf("contours", StringComparison.OrdinalIgnoreCase) < 0 &&
                        name.IndexOf("heightmaps", StringComparison.OrdinalIgnoreCase) < 0)
                        files.Add(found[i]);
                }
            }
            else if (File.Exists(target))
            {
                files.Add(target);
            }
            else
            {
                Console.Error.WriteLine("The requested file or folder was not found.");
                return 2;
            }
        }
        catch
        {
            Console.Error.WriteLine("Could not list the requested folder.");
            return 1;
        }

        for (int i = 0; i < files.Count; i++)
        {
            try
            {
                string hash;
                int imageWidth;
                int imageHeight;
                using (FileStream stream = File.OpenRead(files[i]))
                    hash = HashImage(stream, out imageWidth, out imageHeight);
                MatchResult match = MatchHash(hash, references);
                string level = match.Identified ? match.Level : "unknown";
                Console.WriteLine(files[i] + " " + hash + " " + level + " " +
                    match.Distance.ToString(CultureInfo.InvariantCulture) + " " +
                    match.Margin.ToString(CultureInfo.InvariantCulture));
            }
            catch
            {
                // Skip files that are not readable images.
            }
        }
        return 0;
    }

    private static List<MapReference> LoadReferences(string path)
    {
        string[] lines = File.ReadAllLines(path);
        List<MapReference> references = new List<MapReference>();
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                continue;
            string[] parts = Regex.Split(line, "\\s+");
            if (parts.Length < 3 || parts[0].Length == 0 || parts[1].Length == 0 || !IsHash(parts[2]))
                continue;
            MapReference reference = new MapReference();
            reference.Level = parts[0];
            reference.Group = GetGroup(parts[0]);
            reference.Hash = parts[2].ToLowerInvariant();
            references.Add(reference);
        }
        return references;
    }

    private static void PollOnce(List<MapReference> references, PollTracker tracker)
    {
        MapInfo info;
        try
        {
            string json = DownloadText("http://127.0.0.1:8111/map_info.json", 3000, 1024 * 1024);
            if (!TryReadMapInfo(json, out info))
            {
                GoToNoGame(tracker);
                return;
            }
        }
        catch
        {
            GoToNoGame(tracker);
            return;
        }

        if (!String.Equals(info.Key, tracker.CurrentKey, StringComparison.Ordinal))
        {
            // Keep the older picture when this match only ever showed the loading placeholder.
            if (tracker.CurrentKey != null && tracker.CurrentKeyLastImageHash != null)
                tracker.PreviousKeyImageHash = tracker.CurrentKeyLastImageHash;
            tracker.CurrentKey = info.Key;
            tracker.CurrentKeyLastImageHash = null;
            tracker.CurrentImageHash = null;
            tracker.CurrentImageBytes = null;
            tracker.HasUsableImage = false;
            tracker.StaleImageSince = DateTime.MinValue;
            tracker.NextImageFetch = DateTime.MinValue;
        }
        tracker.Info = info;

        DateTime now = DateTime.UtcNow;
        bool shouldFetch = !tracker.HasUsableImage || tracker.NextImageFetch == DateTime.MinValue || now >= tracker.NextImageFetch;
        if (shouldFetch)
        {
            bool hadUsableImage = tracker.HasUsableImage;
            try
            {
                byte[] imageBytes = DownloadBytes("http://127.0.0.1:8111/map.img", 4000, MaximumImageBytes);
                int width;
                int height;
                string hash;
                using (MemoryStream imageStream = new MemoryStream(imageBytes))
                    hash = HashImage(imageStream, out width, out height);

                if (width <= 128)
                {
                    tracker.HasUsableImage = false;
                    tracker.CurrentImageHash = null;
                    tracker.CurrentImageBytes = null;
                    tracker.StaleImageSince = DateTime.MinValue;
                    tracker.NextImageFetch = DateTime.MinValue;
                    PublishState(MakeState("waiting", "", new List<string>(), info.View, null, null, info));
                    return;
                }

                tracker.HasUsableImage = true;
                tracker.CurrentImageHash = hash;
                tracker.CurrentImageBytes = imageBytes;
                tracker.CurrentKeyLastImageHash = hash;
                DateTime imageSeenAt = DateTime.UtcNow;
                if (String.Equals(hash, tracker.PreviousKeyImageHash, StringComparison.OrdinalIgnoreCase))
                {
                    if (tracker.StaleImageSince == DateTime.MinValue)
                        tracker.StaleImageSince = imageSeenAt;
                }
                else
                {
                    tracker.StaleImageSince = DateTime.MinValue;
                }
                if (!IsStaleImageStillWaiting(tracker, imageSeenAt))
                {
                    tracker.NextImageFetch = imageSeenAt.AddSeconds(hadUsableImage ? 10.0 : 5.0);
                    PublishMatch(references, tracker, imageBytes, hash);
                }
                else
                {
                    tracker.NextImageFetch = DateTime.MinValue;   // look again on every poll until it changes
                    PublishState(MakeState("waiting", "", new List<string>(), info.View, null, null, info));
                }
            }
            catch
            {
                if (hadUsableImage)
                    tracker.NextImageFetch = DateTime.UtcNow.AddSeconds(10.0);
                else
                    tracker.NextImageFetch = DateTime.MinValue;
                if (!hadUsableImage)
                    PublishState(MakeState("waiting", "", new List<string>(), info.View, null, null, info));
            }
        }

        if (tracker.HasUsableImage && !IsStaleImageStillWaiting(tracker, DateTime.UtcNow))
            PublishMatch(references, tracker, tracker.CurrentImageBytes, tracker.CurrentImageHash);
    }

    private static void GoToNoGame(PollTracker tracker)
    {
        if (tracker.CurrentKey != null && tracker.CurrentKeyLastImageHash != null)
            tracker.PreviousKeyImageHash = tracker.CurrentKeyLastImageHash;
        tracker.CurrentKey = null;
        tracker.CurrentKeyLastImageHash = null;
        tracker.CurrentImageHash = null;
        tracker.CurrentImageBytes = null;
        tracker.HasUsableImage = false;
        tracker.StaleImageSince = DateTime.MinValue;
        tracker.NextImageFetch = DateTime.MinValue;
        tracker.Info = null;
        PublishState(MakeState("nogame", "", new List<string>(), "", null, null, null));
    }

    // The game can keep serving the previous match's picture for a while. Only after this long is the same
    // picture taken to mean the same map is being played again.
    private const double LeftoverImageSeconds = 30.0;

    private static bool IsStaleImageStillWaiting(PollTracker tracker, DateTime now)
    {
        return tracker.HasUsableImage && tracker.StaleImageSince != DateTime.MinValue &&
            String.Equals(tracker.CurrentImageHash, tracker.PreviousKeyImageHash, StringComparison.OrdinalIgnoreCase) &&
            (now - tracker.StaleImageSince).TotalSeconds < LeftoverImageSeconds;
    }

    private static void PublishMatch(List<MapReference> references, PollTracker tracker, byte[] imageBytes, string hash)
    {
        if (hash == null)
            return;
        MatchResult result = MatchHash(hash, references);
        if (!result.Identified)
        {
            if (imageBytes != null)
                SaveUnknown(imageBytes, hash, tracker.Info.View);
            PublishState(MakeState("unknown", "unknown", new List<string>(), tracker.Info.View,
                result.Distance, result.Margin, tracker.Info));
        }
        else
        {
            PublishState(MakeState("identified", result.Level, result.Alternatives, tracker.Info.View,
                result.Distance, result.Margin, tracker.Info));
        }
    }

    private static MatchResult MatchHash(string hash, List<MapReference> references)
    {
        Dictionary<string, LevelScore> levelScores = new Dictionary<string, LevelScore>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < references.Count; i++)
        {
            MapReference reference = references[i];
            int distance = HammingDistance(hash, reference.Hash);
            LevelScore score;
            if (!levelScores.TryGetValue(reference.Level, out score))
            {
                score = new LevelScore();
                score.Level = reference.Level;
                score.Group = reference.Group;
                score.Distance = distance;
                levelScores.Add(reference.Level, score);
            }
            else if (distance < score.Distance)
            {
                score.Distance = distance;
            }
        }

        Dictionary<string, int> groupScores = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (LevelScore levelScore in levelScores.Values)
        {
            int best;
            if (!groupScores.TryGetValue(levelScore.Group, out best) || levelScore.Distance < best)
                groupScores[levelScore.Group] = levelScore.Distance;
        }

        MatchResult result = new MatchResult();
        result.Level = "unknown";
        result.Distance = 256;
        result.Margin = -1;
        result.Alternatives = new List<string>();
        if (groupScores.Count == 0)
            return result;

        string bestGroup = null;
        int bestGroupDistance = Int32.MaxValue;
        int secondGroupDistance = Int32.MaxValue;
        foreach (KeyValuePair<string, int> item in groupScores)
        {
            if (item.Value < bestGroupDistance ||
                (item.Value == bestGroupDistance && String.Compare(item.Key, bestGroup, StringComparison.OrdinalIgnoreCase) < 0))
            {
                secondGroupDistance = bestGroupDistance;
                bestGroupDistance = item.Value;
                bestGroup = item.Key;
            }
            else if (item.Value < secondGroupDistance)
            {
                secondGroupDistance = item.Value;
            }
        }

        result.Distance = bestGroupDistance;
        result.Margin = secondGroupDistance == Int32.MaxValue ? -1 : secondGroupDistance - bestGroupDistance;
        LevelScore bestLevel = null;
        foreach (LevelScore item in levelScores.Values)
        {
            if (!String.Equals(item.Group, bestGroup, StringComparison.OrdinalIgnoreCase))
                continue;
            if (bestLevel == null || item.Distance < bestLevel.Distance ||
                (item.Distance == bestLevel.Distance && String.Compare(item.Level, bestLevel.Level, StringComparison.OrdinalIgnoreCase) < 0))
                bestLevel = item;
        }

        if (bestLevel == null)
            return result;
        result.Level = bestLevel.Level;
        result.Identified = result.Distance <= 60 && result.Margin >= 25;
        if (result.Identified)
        {
            List<LevelScore> alternatives = new List<LevelScore>();
            foreach (LevelScore item in levelScores.Values)
            {
                if (String.Equals(item.Group, bestGroup, StringComparison.OrdinalIgnoreCase) &&
                    !String.Equals(item.Level, bestLevel.Level, StringComparison.OrdinalIgnoreCase) &&
                    item.Distance <= bestLevel.Distance + 8)
                    alternatives.Add(item);
            }
            alternatives.Sort(delegate(LevelScore left, LevelScore right)
            {
                int byDistance = left.Distance.CompareTo(right.Distance);
                return byDistance != 0 ? byDistance : String.Compare(left.Level, right.Level, StringComparison.OrdinalIgnoreCase);
            });
            for (int i = 0; i < alternatives.Count; i++)
                result.Alternatives.Add(alternatives[i].Level);
        }
        return result;
    }

    private static string GetGroup(string level)
    {
        string group = level.ToLowerInvariant();
        if (group.StartsWith("avg_", StringComparison.Ordinal))
            group = group.Substring(4);
        else if (group.StartsWith("air_", StringComparison.Ordinal))
            group = group.Substring(4);
        else if (group.StartsWith("avn_", StringComparison.Ordinal))
            group = group.Substring(4);

        if (group.EndsWith("_snow", StringComparison.Ordinal))
            group = group.Substring(0, group.Length - 5);
        else if (group.EndsWith("_winter", StringComparison.Ordinal))
            group = group.Substring(0, group.Length - 7);
        else if (group.EndsWith("_w", StringComparison.Ordinal))
            group = group.Substring(0, group.Length - 2);

        if (group == "nuclear_incident" || group == "alaska_town")
            return "nuclear_incident";
        if (group == "lazzaro_italy" || group == "lazzaro_italy_new_city")
            return "lazzaro_italy";
        if (group == "kursk" || group == "kursk_villages")
            return "kursk";
        if (group == "maginot" || group == "maginot_rework")
            return "maginot";
        if (group == "stalingrad" || group == "stalingrad_factory")
            return "stalingrad";
        return group;
    }

    private static bool TryReadMapInfo(string json, out MapInfo info)
    {
        info = null;
        string valid = GetJsonValue(json, "valid");
        if (!String.Equals(valid, "true", StringComparison.Ordinal))
            return false;

        string generation = GetJsonValue(json, "map_generation");
        string hudType = GetJsonValue(json, "hud_type");
        string mapMin = GetJsonValue(json, "map_min");
        string mapMax = GetJsonValue(json, "map_max");
        if (generation == null || hudType == null || mapMin == null || mapMax == null)
            return false;
        string hudText = Unquote(hudType);
        int hudNumber;
        if (!Int32.TryParse(hudText, NumberStyles.Integer, CultureInfo.InvariantCulture, out hudNumber))
            return false;

        info = new MapInfo();
        info.Generation = generation;
        info.HudType = hudType;
        info.MapMin = mapMin;
        info.MapMax = mapMax;
        info.HudNumber = hudNumber;
        info.View = hudNumber == 0 ? "air" : "ground";
        info.Key = CanonicalJsonValue(generation) + "|" + CanonicalJsonValue(hudType) + "|" +
            CanonicalJsonValue(mapMin) + "|" + CanonicalJsonValue(mapMax);
        return true;
    }

    private static string GetJsonValue(string json, string field)
    {
        string pattern = String.Format(CultureInfo.InvariantCulture,
            "\\\"{0}\\\"\\s*:\\s*(?<v>\\\"(?:\\\\\\\\.|[^\\\"\\\\\\\\])*\\\"|\\[[^\\]]*\\]|\\{{[^}}]*\\}}|true|false|null|-?(?:[0-9]+(?:\\.[0-9]*)?|\\.[0-9]+)(?:[eE][+-]?[0-9]+)?)",
            Regex.Escape(field));
        Match match = Regex.Match(json, pattern, RegexOptions.CultureInvariant);
        return match.Success ? match.Groups["v"].Value : null;
    }

    private static string CanonicalJsonValue(string value)
    {
        StringBuilder result = new StringBuilder(value.Length);
        bool inString = false;
        bool escaped = false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (inString)
            {
                result.Append(c);
                if (escaped)
                    escaped = false;
                else if (c == '\\')
                    escaped = true;
                else if (c == '"')
                    inString = false;
            }
            else if (c == '"')
            {
                inString = true;
                result.Append(c);
            }
            else if (!Char.IsWhiteSpace(c))
            {
                result.Append(c);
            }
        }
        return result.ToString();
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
            return value.Substring(1, value.Length - 2);
        return value;
    }

    private static string DownloadText(string url, int timeoutMilliseconds, int maximumBytes)
    {
        byte[] bytes = DownloadBytes(url, timeoutMilliseconds, maximumBytes);
        return Encoding.UTF8.GetString(bytes);
    }

    private static byte[] DownloadBytes(string url, int timeoutMilliseconds, int maximumBytes)
    {
        HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
        request.Method = "GET";
        request.Timeout = timeoutMilliseconds;
        request.ReadWriteTimeout = timeoutMilliseconds;
        request.Proxy = null;
        request.KeepAlive = false;
        using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
        {
            if (response.ContentLength > maximumBytes)
                throw new InvalidDataException("Response too large.");
            using (Stream input = response.GetResponseStream())
            using (MemoryStream output = new MemoryStream())
            {
                byte[] buffer = new byte[8192];
                int total = 0;
                while (true)
                {
                    int read = input.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                        break;
                    total += read;
                    if (total > maximumBytes)
                        throw new InvalidDataException("Response too large.");
                    output.Write(buffer, 0, read);
                }
                return output.ToArray();
            }
        }
    }

    private static string HashImage(Stream stream, out int width, out int height)
    {
        using (Image image = Image.FromStream(stream, false, true))
        {
            Bitmap bitmap = image as Bitmap;
            if (bitmap != null)
                return HashBitmap(bitmap, out width, out height);
            using (Bitmap copy = new Bitmap(image))
                return HashBitmap(copy, out width, out height);
        }
    }

    private static string HashBitmap(Bitmap bitmap, out int width, out int height)
    {
        width = bitmap.Width;
        height = bitmap.Height;
        if (width <= 0 || height <= 0 || (long)width * (long)height > Int32.MaxValue)
            throw new InvalidDataException("Invalid image dimensions.");

        int sourceWidth = width;
        int sourceHeight = height;

        Rectangle rectangle = new Rectangle(0, 0, width, height);
        BitmapData data = bitmap.LockBits(rectangle, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        byte[] gray = new byte[sourceWidth * sourceHeight];
        try
        {
            int rowSize = Math.Abs(data.Stride);
            Parallel.For<byte[]>(0, sourceHeight,
                delegate() { return new byte[rowSize]; },
                delegate(int y, ParallelLoopState loopState, byte[] row)
                {
                IntPtr rowPointer = IntPtr.Add(data.Scan0, y * data.Stride);
                Marshal.Copy(rowPointer, row, 0, rowSize);
                int grayOffset = y * sourceWidth;
                int pixelOffset = 0;
                for (int x = 0; x < sourceWidth; x++)
                {
                    int blue = row[pixelOffset];
                    int green = row[pixelOffset + 1];
                    int red = row[pixelOffset + 2];
                    gray[grayOffset + x] = (byte)((red * 19595 + green * 38470 + blue * 7471 + 0x8000) >> 16);
                    pixelOffset += 4;
                }
                    return row;
                },
                delegate(byte[] row) { });
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        AxisCoefficients horizontal = MakeCoefficients(sourceWidth, 17);
        AxisCoefficients vertical = MakeCoefficients(sourceHeight, 16);
        byte[] horizontalPass = new byte[sourceHeight * 17];
        Parallel.For(0, sourceHeight, delegate(int y)
        {
            int sourceOffset = y * sourceWidth;
            int targetOffset = y * 17;
            for (int x = 0; x < 17; x++)
            {
                long sum = 1L << (FixedPointBits - 1);
                int[] weights = horizontal.Weights[x];
                int first = horizontal.Starts[x];
                for (int k = 0; k < weights.Length; k++)
                    sum += (long)gray[sourceOffset + first + k] * weights[k];
                horizontalPass[targetOffset + x] = ClampByte((int)(sum >> FixedPointBits));
            }
        });

        byte[] small = new byte[17 * 16];
        for (int y = 0; y < 16; y++)
        {
            int[] weights = vertical.Weights[y];
            int first = vertical.Starts[y];
            for (int x = 0; x < 17; x++)
            {
                long sum = 1L << (FixedPointBits - 1);
                for (int k = 0; k < weights.Length; k++)
                    sum += (long)horizontalPass[(first + k) * 17 + x] * weights[k];
                small[y * 17 + x] = ClampByte((int)(sum >> FixedPointBits));
            }
        }

        const string digits = "0123456789abcdef";
        char[] hash = new char[64];
        int bitIndex = 0;
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x += 4)
            {
                int nibble = 0;
                for (int j = 0; j < 4; j++)
                {
                    nibble <<= 1;
                    if (small[y * 17 + x + j] < small[y * 17 + x + j + 1])
                        nibble |= 1;
                }
                hash[bitIndex++] = digits[nibble];
            }
        }
        return new string(hash);
    }

    private sealed class AxisCoefficients
    {
        public int[] Starts;
        public int[][] Weights;
    }

    private static AxisCoefficients MakeCoefficients(int inputSize, int outputSize)
    {
        AxisCoefficients result = new AxisCoefficients();
        result.Starts = new int[outputSize];
        result.Weights = new int[outputSize][];
        double scale = (double)inputSize / (double)outputSize;
        double filterScale = Math.Max(scale, 1.0);
        double support = 2.0 * filterScale;
        for (int output = 0; output < outputSize; output++)
        {
            double center = (output + 0.5) * scale;
            int first = (int)(center - support + 0.5);
            if (first < 0)
                first = 0;
            int last = (int)(center + support + 0.5);
            if (last > inputSize)
                last = inputSize;
            int count = last - first;
            double[] raw = new double[count];
            double total = 0.0;
            double inverseScale = 1.0 / filterScale;
            double distance = (first - center + 0.5) * inverseScale;
            for (int i = 0; i < count; i++)
            {
                raw[i] = Bicubic(distance);
                total += raw[i];
                distance += inverseScale;
            }
            int[] fixedWeights = new int[count];
            for (int i = 0; i < count; i++)
                fixedWeights[i] = (int)Math.Floor(raw[i] / total * FixedPointOne + 0.5);
            result.Starts[output] = first;
            result.Weights[output] = fixedWeights;
        }
        return result;
    }

    private static double Bicubic(double value)
    {
        const double a = -0.5;
        if (value < 0.0)
            value = -value;
        if (value < 1.0)
            return ((a + 2.0) * value - (a + 3.0)) * value * value + 1.0;
        if (value < 2.0)
            return (((a * value - 5.0 * a) * value + 8.0 * a) * value - 4.0 * a);
        return 0.0;
    }

    private static byte ClampByte(int value)
    {
        if (value < 0)
            return 0;
        if (value > 255)
            return 255;
        return (byte)value;
    }

    private static int HammingDistance(string left, string right)
    {
        int distance = 0;
        for (int i = 0; i < 64; i++)
            distance += NibbleBits[HexValue(left[i]) ^ HexValue(right[i])];
        return distance;
    }

    private static int HexValue(char value)
    {
        if (value >= '0' && value <= '9')
            return value - '0';
        if (value >= 'a' && value <= 'f')
            return value - 'a' + 10;
        return value - 'A' + 10;
    }

    private static int[] MakeNibbleBits()
    {
        int[] bits = new int[16];
        for (int i = 0; i < bits.Length; i++)
        {
            int value = i;
            int count = 0;
            while (value != 0)
            {
                count += value & 1;
                value >>= 1;
            }
            bits[i] = count;
        }
        return bits;
    }

    private static bool IsHash(string hash)
    {
        if (hash == null || hash.Length != 64)
            return false;
        for (int i = 0; i < hash.Length; i++)
        {
            char c = hash[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        }
        return true;
    }

    private static void SaveUnknown(byte[] imageBytes, string hash, string view)
    {
        try
        {
            lock (UnknownHashes)
            {
                if (!UnknownHashes.Add(hash))
                    return;
                string directory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "unknown-maps");
                if (!Directory.Exists(directory))
                    Directory.CreateDirectory(directory);
                string fileName = hash.Substring(0, 16) + "-" + view + ".jpg";
                string path = Path.Combine(directory, fileName);
                if (File.Exists(path))
                    return;
                if (Directory.GetFiles(directory).Length >= 20)
                    return;
                using (MemoryStream stream = new MemoryStream(imageBytes))
                using (Image image = Image.FromStream(stream, false, true))
                    image.Save(path, ImageFormat.Jpeg);
            }
        }
        catch
        {
            // Unknown-map archival must not affect polling.
        }
    }

    private static MapState MakeState(string status, string map, List<string> alternatives, string view,
        int? distance, int? margin, MapInfo info)
    {
        MapState state = new MapState();
        state.Status = status;
        state.Map = map;
        state.Alternatives = alternatives;
        state.View = view;
        state.Distance = distance;
        state.Margin = margin;
        state.Generation = info == null ? "null" : info.Generation;
        state.HudType = info == null ? "null" : info.HudType;
        state.MapMin = info == null ? "null" : info.MapMin;
        state.MapMax = info == null ? "null" : info.MapMax;
        state.CheckedAt = UnixMilliseconds();
        return state;
    }

    private static void PublishState(MapState state)
    {
        bool changed;
        string consoleText;
        lock (StateLock)
        {
            SharedState = state;
            string signature = state.Status + "|" + state.Map + "|" + state.View;
            changed = !String.Equals(signature, LastConsoleState, StringComparison.Ordinal);
            if (changed)
                LastConsoleState = signature;
            if (state.Status == "nogame")
                consoleText = "Map: no game";
            else if (state.Status == "waiting")
                consoleText = "Map: waiting (" + state.View + ")";
            else
                consoleText = "Map: " + state.Map + " (" + state.View + ")";
        }
        if (changed)
        {
            try { Console.WriteLine(consoleText); }
            catch { }
        }
    }

    private static void ListenLoop(HttpListener listener)
    {
        while (Running)
        {
            try
            {
                HttpListenerContext context = listener.GetContext();
                try
                {
                    HandleRequest(context);
                }
                catch
                {
                    try { context.Response.StatusCode = 404; context.Response.Close(); }
                    catch { }
                }
            }
            catch (HttpListenerException)
            {
                if (Running)
                    Thread.Sleep(100);
            }
            catch
            {
                if (Running)
                    Thread.Sleep(100);
            }
        }
    }

    private static void HandleRequest(HttpListenerContext context)
    {
        HttpListenerRequest request = context.Request;
        HttpListenerResponse response = context.Response;
        string origin = request.Headers["Origin"];
        // Windows opens the port on every network card, so refuse anything that is not this PC.
        if (!request.IsLocal || (origin != null && !IsAllowedOrigin(origin)))
        {
            response.StatusCode = 403;
            response.ContentLength64 = 0;
            response.Close();
            return;
        }

        response.Headers["Vary"] = "Origin";
        response.Headers["Cache-Control"] = "no-store";
        response.Headers["Access-Control-Allow-Private-Network"] = "true";
        response.Headers["Access-Control-Allow-Methods"] = "GET, OPTIONS";
        if (origin != null)
            response.Headers["Access-Control-Allow-Origin"] = origin;

        string path = request.Url == null ? "" : request.Url.AbsolutePath;
        if (path == "/map" && request.HttpMethod == "OPTIONS")
        {
            response.StatusCode = 204;
            response.ContentLength64 = 0;
            response.Close();
            return;
        }
        if (path != "/map" || request.HttpMethod != "GET")
        {
            response.StatusCode = 404;
            response.ContentLength64 = 0;
            response.Close();
            return;
        }

        MapState state;
        lock (StateLock)
            state = SharedState;
        string body = StateToJson(state);
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        response.StatusCode = 200;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes, 0, bytes.Length);
        response.Close();
    }

    private static bool IsAllowedOrigin(string origin)
    {
        return origin == "https://attackthedpoint.com" ||
            origin == "https://www.attackthedpoint.com" ||
            origin == "http://localhost:3000" ||
            origin == "http://127.0.0.1:3000";
    }

    private static string StateToJson(MapState state)
    {
        if (state == null)
            state = MakeState("nogame", "", new List<string>(), "", null, null, null);
        StringBuilder json = new StringBuilder();
        json.Append("{\"app\":\"atdp-map-helper\",\"version\":\"").Append(Version).Append("\"");
        json.Append(",\"status\":\"").Append(EscapeJson(state.Status)).Append("\"");
        json.Append(",\"map\":\"").Append(EscapeJson(state.Map)).Append("\"");
        json.Append(",\"alternatives\":[");
        for (int i = 0; i < state.Alternatives.Count; i++)
        {
            if (i != 0)
                json.Append(',');
            json.Append('"').Append(EscapeJson(state.Alternatives[i])).Append('"');
        }
        json.Append(']');
        json.Append(",\"view\":\"").Append(EscapeJson(state.View)).Append("\"");
        json.Append(",\"distance\":").Append(state.Distance.HasValue ? state.Distance.Value.ToString(CultureInfo.InvariantCulture) : "null");
        json.Append(",\"margin\":").Append(state.Margin.HasValue ? state.Margin.Value.ToString(CultureInfo.InvariantCulture) : "null");
        json.Append(",\"generation\":").Append(state.Generation ?? "null");
        json.Append(",\"hud_type\":").Append(state.HudType ?? "null");
        json.Append(",\"map_min\":").Append(state.MapMin ?? "null");
        json.Append(",\"map_max\":").Append(state.MapMax ?? "null");
        json.Append(",\"checkedAt\":").Append(state.CheckedAt.ToString(CultureInfo.InvariantCulture)).Append('}');
        return json.ToString();
    }

    private static string EscapeJson(string value)
    {
        if (value == null)
            return "";
        StringBuilder escaped = new StringBuilder(value.Length + 8);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '"')
                escaped.Append("\\\"");
            else if (c == '\\')
                escaped.Append("\\\\");
            else if (c == '\b')
                escaped.Append("\\b");
            else if (c == '\f')
                escaped.Append("\\f");
            else if (c == '\n')
                escaped.Append("\\n");
            else if (c == '\r')
                escaped.Append("\\r");
            else if (c == '\t')
                escaped.Append("\\t");
            else if (c < 32)
                escaped.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else
                escaped.Append(c);
        }
        return escaped.ToString();
    }

    private static long UnixMilliseconds()
    {
        DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        return (long)(DateTime.UtcNow - epoch).TotalMilliseconds;
    }
}
