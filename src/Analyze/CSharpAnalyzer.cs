using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using VyshBuild;

interface IArtifactAnalyzer
{
    string Profile { get; }
    BuildReport Analyze(Guid id, string name, Stream content, CancellationToken ct);
}

sealed class CSharpAnalyzer : IArtifactAnalyzer
{
    public string Profile => "csharp-v1";
    private static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> Excluded = new(["bin", "obj", "build", ".git"], IgnoreCase);
    private static readonly HashSet<string> Readmes = new(["README", "README.md", "README.txt", "README.rst"], IgnoreCase);
    private static readonly HashSet<string> OtherArchives = new([".rar", ".7z", ".tar", ".gz", ".bz2", ".xz", ".tgz", ".cab", ".zst"], IgnoreCase);

    public BuildReport Analyze(Guid id, string name, Stream content, CancellationToken ct)
    {
        var facts = new Facts();
        try
        {
            if (content.Length == 0) throw new InvalidDataException("Пустой входной файл.");
            Span<byte> signature = stackalloc byte[4];
            var count = content.ReadAtLeast(signature, signature.Length, throwOnEndOfStream: false);
            content.Position = 0;
            if (IgnoreCase.Equals(Path.GetExtension(name), ".zip") ||
                (count == 4 && signature is [0x50, 0x4B, 0x03, 0x04] or [0x50, 0x4B, 0x05, 0x06] or [0x50, 0x4B, 0x07, 0x08]))
            {
                using var zip = new ZipArchive(content, ZipArchiveMode.Read, true);
                foreach (var entry in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var parts = entry.FullName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
                        .Where(p => p != ".").ToArray();
                    if (entry.Name.Length == 0 || parts.Length == 0 || parts.SkipLast(1).Any(Excluded.Contains)) continue;
                    if (parts.Contains("..") || entry.FullName.StartsWith('/'))
                        throw new InvalidDataException("В архиве есть недопустимый путь.");
                    using var input = entry.Open();
                    using var temp = TempFile.Open();
                    var crc = Crc.Copy(input, temp, ct);
                    if (temp.Length != entry.Length || crc != entry.Crc32)
                        throw new InvalidDataException("Неверная контрольная сумма ZIP.");
                    temp.Position = 0;
                    facts.Inspect(string.Join('/', parts), temp, ct);
                }
            }
            else if (OtherArchives.Contains(Path.GetExtension(name)))
                throw new InvalidDataException("Этот формат архива не поддерживается.");
            else facts.Inspect(name, content, ct);
        }
        catch (InvalidDataException e)
        {
            facts = new Facts();
            facts.Notes.Add($"Непригодный файл: {e.Message}");
        }
        return facts.Report(id, Profile);
    }

    private sealed record Readme(string Path, bool HasText, bool Command, long Size);
    private sealed class Facts
    {
        private readonly List<string> projects = [], sources = [], tests = [];
        private readonly List<Readme> readmes = [];
        private int sourceCount, projectCount;
        private long sourceBytes;
        private bool solution;
        public List<string> Notes { get; } = [];

        public void Inspect(string path, Stream data, CancellationToken ct)
        {
            var ext = Path.GetExtension(path);
            bool project = IgnoreCase.Equals(ext, ".csproj"), source = IgnoreCase.Equals(ext, ".cs");
            bool readme = Readmes.Contains(Path.GetFileName(path));
            if (IgnoreCase.Equals(ext, ".sln")) solution = true;
            if (source) { sourceCount++; sourceBytes += data.Length; }
            if (project) projectCount++;
            if (!project && !source && !readme) return;
            try
            {
                using var reader = OpenText(data);
                if (project)
                {
                    var (valid, test) = InspectProject(reader);
                    if (valid) projects.Add(path);
                    if (valid && test) tests.Add(path);
                }
                else
                {
                    var (hasText, command) = InspectText(reader, readme, ct);
                    if (source && hasText) sources.Add(path);
                    if (readme) readmes.Add(new(path, hasText, command, data.Length));
                }
            }
            catch (Exception e) when (e is XmlException or DecoderFallbackException)
            {
                Notes.Add($"{path}: ошибка XML или декодирования текста.");
                if (readme) readmes.Add(new(path, false, false, data.Length));
            }
        }

        public BuildReport Report(Guid id, string version)
        {
            var readme = readmes.OrderByDescending(r => r.HasText).ThenBy(r => r.Path.Count(c => c == '/'))
                .ThenBy(r => r.Path, StringComparer.Ordinal).FirstOrDefault();
            var dirs = projects.Select(p => p[..(p.LastIndexOf('/') + 1)]).Distinct(IgnoreCase).ToArray();
            var linked = sources.FirstOrDefault(s => dirs.Any(d => s.StartsWith(d, StringComparison.OrdinalIgnoreCase)));
            var criteria = new List<CriterionResult>();
            void Add(string group, string label, bool mandatory, int points, string? evidence, string missing) =>
                criteria.Add(new(group, label, mandatory, evidence ?? "Нет", evidence == null ? 0 : points, points, evidence == null ? missing : "Условие выполнено."));
            Add("Проект", "Корректный .csproj", true, 35, projects.FirstOrDefault(), "Нет читаемого XML с корнем Project.");
            Add("Исходники", "Непустой .cs", true, 30, sources.FirstOrDefault(), "Нет непустого исходника C#.");
            Add("Исходники", "Исходник внутри проекта", true, 10, linked, "Нет непустого исходника в каталоге корректного проекта.");
            Add("Документация", "Непустой README", true, 15, readme?.HasText == true ? readme.Path : null, "Отсутствует непустой README.");
            Add("Документация", "Команда dotnet в README", false, 5, readme?.Command == true ? readme.Path : null, "В выбранном README нет команды сборки, запуска или тестирования.");
            Add("Тесты", "Признак тестового проекта", false, 5, tests.FirstOrDefault(), "В корректных проектах нет признака тестов.");
            var category = readme switch { null => "Отсутствует", { HasText: false } => "Пустой", { Size: < 1024 } => "Короткий", { Size: < 4096 } => "Средний", _ => "Длинный" };
            var raw = criteria.Sum(c => c.Points);
            var success = criteria.All(c => !c.Required || c.Points == c.Maximum);
            var penalty = success ? 0 : 25;
            return new(id, version, DateTimeOffset.UtcNow, success, criteria.GroupBy(c => c.Group).ToDictionary(g => g.Key, g => g.Sum(c => c.Points)),
                raw, penalty, Math.Max(0, raw - penalty), criteria.ToArray(), new(solution, projectCount, sourceCount, sourceBytes, category, readme?.Path), Notes);
        }
    }

    private static StreamReader OpenText(Stream stream)
    {
        Span<byte> prefix = stackalloc byte[3];
        int n = stream.ReadAtLeast(prefix, 3, false);
        Encoding enc = new UTF8Encoding(false, true);
        int start = 0;
        if (n >= 2 && ((prefix[0] == 255 && prefix[1] == 254) || (prefix[0] == 254 && prefix[1] == 255)))
        { enc = new UnicodeEncoding(prefix[0] == 254, false, true); start = 2; }
        else if (n == 3 && prefix.SequenceEqual(new byte[] { 239, 187, 191 })) start = 3;
        stream.Position = start;
        return new StreamReader(stream, enc, false, 8192, true);
    }

    private static (bool Valid, bool Test) InspectProject(TextReader text)
    {
        using var xml = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        bool valid = xml.MoveToContent() == XmlNodeType.Element && xml.LocalName == "Project";
        bool test = false;
        while (!xml.EOF)
        {
            if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "PackageReference")
                test |= IgnoreCase.Equals(xml.GetAttribute("Include") ?? xml.GetAttribute("Update"), "Microsoft.NET.Test.Sdk");
            if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "IsTestProject")
            { test |= IgnoreCase.Equals(xml.ReadElementContentAsString().Trim(), "true"); continue; }
            xml.Read();
        }
        return (valid, test);
    }

    private static readonly Regex Command = new(@"\bdotnet (?:build|run|test)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static (bool Text, bool Command) InspectText(TextReader reader, bool checkCommand, CancellationToken ct)
    {
        var buffer = new char[8192];
        bool hasText = false, command = false, space = false;
        string tail = "";
        int n;
        while ((n = reader.Read(buffer, 0, buffer.Length)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            var part = new StringBuilder(tail);
            foreach (char c in buffer.AsSpan(0, n))
            {
                bool white = char.IsWhiteSpace(c);
                hasText |= !white;
                if (checkCommand && !command && !(space && white)) part.Append(white ? ' ' : c);
                space = white;
            }
            if (!checkCommand || command) continue;
            var chunk = part.ToString();
            var m = Command.Match(chunk);
            command = m.Success && m.Index + m.Length < chunk.Length;
            if (chunk.Length > 40) tail = "x" + chunk[^40..]; else tail = chunk;
        }
        return (hasText, command || (checkCommand && Command.IsMatch(tail)));
    }
}

static class TempFile
{
    public static FileStream Open() => new(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
}

static class Crc
{
    private static readonly uint[] Table = Enumerable.Range(0, 256).Select(i =>
    {
        uint v = (uint)i;
        for (int bit = 0; bit < 8; bit++) v = (v & 1) == 1 ? 0xedb88320u ^ (v >> 1) : v >> 1;
        return v;
    }).ToArray();

    public static uint Copy(Stream input, Stream output, CancellationToken ct)
    {
        uint crc = uint.MaxValue;
        var block = new byte[81920];
        int n;
        while ((n = input.Read(block)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            foreach (byte value in block.AsSpan(0, n)) crc = Table[(crc ^ value) & 255] ^ (crc >> 8);
            output.Write(block, 0, n);
        }
        return ~crc;
    }
}
