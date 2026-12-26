#:property PublishAot=false
#:property Nullable=enable

// Skips CI tests whose inputs already passed.
//
// Every unit (a test project, usually) gets a key: a hash of everything that can change its result. A green job
// uploads its keys as a small artifact, the ledger. A later job skips each unit whose key is in a recent ledger.
//
//   dotnet run .github/test-ledger/test-ledger.cs -- plan --leg <leg> [--force]
//       Writes .test-ledger/plan.json and .test-ledger/selected.slnx, and the step outputs
//       any=true|false and selected=|unit|unit|. Any doubt (no token, API error) selects everything.
//   dotnet run .github/test-ledger/test-ledger.cs -- record
//       Writes .test-ledger/ledger.json. Call it only after every selected unit passed.
//   dotnet run .github/test-ledger/test-ledger.cs -- selftest
//
// config.json, next to this file:
//   maxAgeDays  how long a pass counts. Bounds what a key cannot see, such as floating package versions.
//   ignore      files no unit depends on. Later patterns win, and a leading ! takes a file back out.
//   units       optional per-unit settings, by unit name:
//     reads     files the unit's tests read from the checkout, on top of its projects. Overrides ignore.
//     roots     projects, for a unit that is not itself a project
//   legs        one per CI job: workflow (part of the key) and either solution or units
//
// A key covers: the leg, OS, architecture and .NET SDK, the unit's projects and all they reference, files its
// projects name by relative path, build files (Directory.*.props and the like) in or above those projects, and every
// file outside all projects that is not ignored. Two cases depend on the whole checkout: a ProjectReference this file
// cannot resolve, and, unless its config has reads, a test project whose source looks for the repository root.
//
// A ledger is trusted when the run that uploaded it came from this repository. Anyone who can push here can also edit
// the workflow to pass, so the ledger gives them nothing new. The workflow and this folder are part of every key, so a
// branch that breaks either one cannot record a pass that main would accept unless main has the same break.
//
// This file is copied verbatim between repositories. Only config.json differs.

using System.IO.Compression;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

return args switch
{
    ["plan", ..] => await Shell.Plan(args),
    ["record"] => Shell.Record(),
    ["selftest"] => SelfTest.Run(),
    _ => Shell.Fail("usage: plan --leg <leg> [--force] | record | selftest"),
};

// ---- Core: values in, values out ----

record Unit(string Name, IReadOnlyList<string> Roots, IReadOnlyList<string>? Reads);

record Entry(string Key, string Unit, DateTimeOffset TestedAt);

record Decision(string Unit, string Key, DateTimeOffset? PassedAt);

static class Core
{
    // `*` stays inside one folder, `**` crosses folders.
    public static bool Matches(string pattern, string path) =>
        Regex.IsMatch(
            path,
            "^" + Regex.Escape(pattern).Replace(@"\*\*/", "(.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*") + "$"
        );

    // Ordered patterns: the last match decides.
    public static bool Selects(IReadOnlyList<string> patterns, string path)
    {
        for (var i = patterns.Count - 1; i >= 0; i--)
        {
            var negated = patterns[i].StartsWith('!');
            if (Matches(negated ? patterns[i][1..] : patterns[i], path))
                return !negated;
        }
        return false;
    }

    public static string? Normalize(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Replace('\\', '/').Split('/'))
        {
            if (part is "" or ".")
                continue;
            if (part != "..")
                parts.Add(part);
            else if (parts.Count == 0)
                return null;
            else
                parts.RemoveAt(parts.Count - 1);
        }
        return string.Join('/', parts);
    }

    public static string Folder(string path) => path.LastIndexOf('/') is var i and >= 0 ? path[..i] : "";

    // Every ..\ path the project file mentions, cut at the first wildcard or property. Deliberately broad: a mention in a
    // comment only adds an input.
    public static IReadOnlyList<string> RelativePaths(string projectPath, string xml) =>
        [
            .. Regex
                .Matches(xml, @"(?:\.\.[\\/])+[^""'<>;|*?$\r\n]*")
                .Select(m => Normalize(Folder(projectPath) + "/" + m.Value.Trim()))
                .OfType<string>()
                .Distinct(),
        ];

    // Null stands for a reference that needs MSBuild to resolve, such as one written with a property or a wildcard.
    public static IReadOnlyList<string?> ProjectReferences(string projectPath, string xml) =>
        [
            .. Regex
                .Matches(Regex.Replace(xml, "<!--.*?-->", "", RegexOptions.Singleline), @"<ProjectReference\s(?:[^>""']|""[^""]*""|'[^']*')*?Include\s*=\s*(?:""([^""]*)""|'([^']*)')")
                .SelectMany(m => (m.Groups[1].Value + m.Groups[2].Value).Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                .Select(p => Regex.Replace(p, @"^\$\(MSBuild(ThisFile|Project)Directory\)[\\/]?", ""))
                .Select(p => p.IndexOfAny(['$', '*', '?', '@', '%']) >= 0 ? null : Normalize(Folder(projectPath) + "/" + p))
                .Distinct(),
        ];

    // An import whose references nothing here reads: .props and .targets files are checked in Repository.Create.
    public static bool HasOpaqueImport(string xml) =>
        Regex
            .Matches(Regex.Replace(xml, "<!--.*?-->", "", RegexOptions.Singleline), @"<Import\s(?:[^>""']|""[^""]*""|'[^']*')*?Project\s*=\s*(?:""([^""]*)""|'([^']*)')")
            .Any(m => !Regex.IsMatch(m.Groups[1].Value + m.Groups[2].Value, @"\.(props|targets)('.*\)\))?$", RegexOptions.IgnoreCase));

    // Files that MSBuild, NuGet or the compiler picks up from a project's folder and every folder above it.
    public static bool IsBuildFile(string path) =>
        Regex.IsMatch(path, @"(^|/)(Directory\.[^/]*\.(props|targets|rsp)|nuget\.config|global\.json|\.editorconfig|\.globalconfig)$", RegexOptions.IgnoreCase);

    public static bool IsInOrAbove(string folder, string other) => folder == "" || other == folder || other.StartsWith(folder + "/");

    public static HashSet<string> Closure(IEnumerable<string> roots, Func<string, IEnumerable<string>> references)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<string>(roots);
        while (stack.TryPop(out var project))
            if (seen.Add(project))
                foreach (var next in references(project))
                    stack.Push(next);
        return seen;
    }

    // The deepest project folder that holds the file.
    public static string? Owner(string file, IReadOnlyDictionary<string, string> projectByFolder)
    {
        for (var folder = Folder(file); folder != ""; folder = Folder(folder))
            if (projectByFolder.TryGetValue(folder, out var project))
                return project;
        return null;
    }

    public static bool IsTestProject(string path) => Regex.IsMatch(path, @"Tests?\.csproj$");

    public static bool LooksForRepositoryRoot(string source) =>
        Regex.IsMatch(source, @"CallerFilePath|\.slnx?""|""\.git""|""\.\.""|""\.\.[\\/]");

    // Test projects, plus whatever the solution builds that no test project references.
    public static IReadOnlyList<Unit> SolutionUnits(
        IReadOnlyList<string> projects,
        Func<string, IEnumerable<string>> references,
        Func<string, IReadOnlyList<string>?> reads
    )
    {
        var tests = projects.Where(IsTestProject).ToList();
        var covered = Closure(tests, references);
        var rest = projects.Where(p => !covered.Contains(p)).ToList();
        var referenced = rest.SelectMany(references).ToHashSet();
        return
        [
            .. tests
                .Concat(rest.Where(p => !referenced.Contains(p)))
                .Select(p => new Unit(NameOf(p), [p], reads(NameOf(p)))),
        ];
    }

    public static string NameOf(string projectPath) => Path.GetFileNameWithoutExtension(projectPath);

    public static string Key(IEnumerable<string> environment, IEnumerable<KeyValuePair<string, string>> inputs)
    {
        var text = new StringBuilder("test-ledger 1\n");
        foreach (var line in environment)
            text.Append(line).Append('\n');
        foreach (var (path, blob) in inputs.OrderBy(i => i.Key, StringComparer.Ordinal))
            text.Append(blob).Append(' ').Append(path).Append('\n');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    public static IReadOnlyList<Decision> Decide(
        IEnumerable<(string Unit, string Key)> units,
        IEnumerable<Entry> ledger,
        DateTimeOffset now,
        TimeSpan maxAge
    )
    {
        var passed = ledger
            .Where(e => e.TestedAt <= now && now - e.TestedAt < maxAge)
            .GroupBy(e => e.Key)
            .ToDictionary(g => g.Key, g => g.Max(e => e.TestedAt));
        return [.. units.Select(u => new Decision(u.Unit, u.Key, passed.TryGetValue(u.Key, out var at) ? at : null))];
    }
}

record Repository(
    IReadOnlyDictionary<string, string> Blobs,
    IReadOnlyDictionary<string, string> ProjectByFolder,
    Func<string, IReadOnlyList<string>> RelativePaths,
    Func<string, IReadOnlyList<string>> References,
    Func<string, bool> HasUnresolvedReference,
    Func<Unit, bool> LooksForRoot
)
{
    public static Repository Create(IReadOnlyDictionary<string, string> blobs, Func<string, string> read)
    {
        var projects = blobs.Keys.Where(p => p.EndsWith(".csproj")).ToHashSet();
        // Two projects in one folder share its files, so either one stands for the folder.
        var byFolder = projects.Order(StringComparer.Ordinal).GroupBy(Core.Folder).ToDictionary(g => g.Key, g => g.First());
        var paths = new Dictionary<string, IReadOnlyList<string>>();
        var refs = new Dictionary<string, IReadOnlyList<string>>();
        // References from a shared build file resolve against each importing project, so do not guess which.
        var shared = blobs
            .Keys.Where(f => Regex.IsMatch(f, @"\.(props|targets)$", RegexOptions.IgnoreCase))
            .Select(read)
            .Any(xml => xml.Contains("<ProjectReference") || Core.HasOpaqueImport(xml));
        var unresolved = new HashSet<string>();
        foreach (var project in projects)
        {
            var xml = read(project);
            if (shared || Core.HasOpaqueImport(xml) || Core.ProjectReferences(project, xml).Any(r => r is null || !projects.Contains(r)))
                unresolved.Add(project);
            paths[project] = Core.RelativePaths(project, xml);
            refs[project] = [.. paths[project].Concat(Core.ProjectReferences(project, xml).OfType<string>()).Where(projects.Contains).Distinct()];
        }
        return new(
            blobs,
            byFolder,
            p => paths[p],
            p => refs[p],
            unresolved.Contains,
            unit =>
                blobs.Keys.Any(f =>
                    f.EndsWith(".cs")
                    && unit.Roots.Any(r => Core.IsTestProject(r) && f.StartsWith(Core.Folder(r) + "/"))
                    && Core.LooksForRepositoryRoot(read(f))
                )
        );
    }

    public IReadOnlyList<string> Inputs(Unit unit, IReadOnlyList<string> ignore, string workflow)
    {
        var closure = Core.Closure(unit.Roots, References);
        var folders = closure.Select(Core.Folder).ToHashSet();
        var named = closure.SelectMany(RelativePaths).ToHashSet();
        var reads = closure.Any(HasUnresolvedReference) ? ["**"] : unit.Reads ?? (LooksForRoot(unit) ? ["**"] : []);

        bool IsInput(string file)
        {
            if (file == workflow || file.StartsWith(".github/test-ledger/"))
                return true;
            if (Core.Selects(reads, file))
                return true;
            if (Core.IsBuildFile(file) && folders.Any(f => Core.IsInOrAbove(Core.Folder(file), f)))
                return true;
            if (named.Contains(file))
                return true;
            for (var folder = Core.Folder(file); folder != ""; folder = Core.Folder(folder))
                if (named.Contains(folder) && !folders.Contains(folder))
                    return true;
            if (Core.Selects(ignore, file))
                return false;
            return Core.Owner(file, ProjectByFolder) is not { } owner || folders.Contains(Core.Folder(owner));
        }

        return [.. Blobs.Keys.Where(IsInput)];
    }
}

// ---- Shell: git, the GitHub API, files ----

static class Shell
{
    const string Work = ".test-ledger";

    public static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }

    public static async Task<int> Plan(string[] args)
    {
        var leg = args.SkipWhile(a => a != "--leg").Skip(1).FirstOrDefault();
        if (leg is null)
            return Fail("plan needs --leg <leg>");
        var force = args.Contains("--force");

        Directory.SetCurrentDirectory(Git("rev-parse", "--show-toplevel").Trim());
        var config = JsonNode.Parse(File.ReadAllText(".github/test-ledger/config.json"))!;
        if (config["legs"]![leg] is not { } legConfig)
            return Fail($"config.json has no leg '{leg}'");
        var workflow = (string)legConfig["workflow"]!;
        var ignore = Strings(config["ignore"]) ?? [];
        var maxAge = TimeSpan.FromDays((double)config["maxAgeDays"]!);

        // HEAD, not the working tree: a workflow may have edited files (nuget.config) before this runs.
        var repository = Repository.Create(Tree(), File.ReadAllText);
        IReadOnlyList<string>? Reads(string name) => Strings(config["units"]?[name]?["reads"]);
        var units = legConfig["solution"] is { } solution
            ? Core.SolutionUnits(SolutionProjects((string)solution!), repository.References, Reads)
            : [.. Strings(legConfig["units"])!.Select(u => Named(u, config, repository, Reads))];

        string[] environment =
        [
            leg,
            $"{(OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux")} {RuntimeInformation.OSArchitecture}",
            Run("dotnet", "--version").Trim(),
        ];
        var inputs = units.ToDictionary(u => u.Name, u => repository.Inputs(u, ignore, workflow));
        var keys = units
            .Select(u => (u.Name, Core.Key(environment, inputs[u.Name].Select(f => KeyValuePair.Create(f, repository.Blobs[f])))))
            .ToList();

        IReadOnlyList<Entry> ledger = force ? [] : await Ledger(leg);
        var decisions = Core.Decide(keys, ledger, DateTimeOffset.UtcNow, maxAge);
        var selected = units.Zip(decisions).Where(p => p.Second.PassedAt is null).Select(p => p.First).ToList();

        Directory.CreateDirectory(Work);
        File.WriteAllText(
            $"{Work}/plan.json",
            new JsonArray([.. decisions.Select(d => new JsonObject { ["unit"] = d.Unit, ["key"] = d.Key, ["passedAt"] = d.PassedAt?.ToString("O") })]).ToJsonString()
        );
        // The whole closure, because a solution build gives a reference it does not list the Debug configuration.
        File.WriteAllText(
            $"{Work}/selected.slnx",
            "<Solution>\n"
                + string.Concat(Core.Closure(selected.SelectMany(u => u.Roots), repository.References).Order(StringComparer.Ordinal).Select(p => $"  <Project Path=\"../{p}\" />\n"))
                + "</Solution>\n"
        );

        Append("GITHUB_OUTPUT", $"any={(selected.Count > 0 ? "true" : "false")}\nselected=|{string.Join('|', selected.Select(u => u.Name))}|\n");
        var report = new StringBuilder($"### Test ledger: {leg}\n\n{selected.Count} of {units.Count} selected, {repository.Blobs.Count} files in the checkout\n\n| Unit | Decision | Input files | Key |\n|---|---|---|---|\n");
        foreach (var d in decisions)
            report.Append($"| {d.Unit} | {(d.PassedAt is { } at ? $"skip, passed {at:yyyy-MM-dd HH:mm}Z" : "run")} | {inputs[d.Unit].Count} | `{d.Key[..12]}` |\n");
        Append("GITHUB_STEP_SUMMARY", report.ToString());
        Console.WriteLine(report);
        return 0;
    }

    public static int Record()
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        // A skipped unit keeps the time it really ran, so a pass cannot renew itself past maxAgeDays.
        var entries = JsonNode.Parse(File.ReadAllText($"{Work}/plan.json"))!
            .AsArray()
            .Select(d => (JsonNode)new JsonObject { ["key"] = (string)d!["key"]!, ["unit"] = (string)d["unit"]!, ["testedAt"] = (string?)d["passedAt"] ?? now });
        File.WriteAllText($"{Work}/ledger.json", new JsonArray([.. entries]).ToJsonString());
        return 0;
    }

    static Unit Named(string name, JsonNode config, Repository repository, Func<string, IReadOnlyList<string>?> reads)
    {
        var roots = Strings(config["units"]?[name]?["roots"]) ?? [.. repository.Blobs.Keys.Where(p => p.EndsWith($"/{name}.csproj"))];
        return roots.Count > 0 && roots.All(repository.Blobs.ContainsKey)
            ? new(name, roots, reads(name))
            : throw new InvalidOperationException($"unit '{name}' does not name existing projects");
    }

    static IReadOnlyList<string>? Strings(JsonNode? node) => node is null ? null : [.. node.AsArray().Select(n => (string)n!)];

    static IReadOnlyList<string> SolutionProjects(string solution) =>
        [
            .. Regex
                .Matches(File.ReadAllText(solution), @"<Project\s[^>]*Path\s*=\s*""([^""]+)""")
                .Select(m => Core.Normalize(Core.Folder(solution) + "/" + m.Groups[1].Value)!),
        ];

    static Dictionary<string, string> Tree() =>
        Git("ls-tree", "-r", "-z", "HEAD")
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t', 2))
            .ToDictionary(p => p[1], p => p[0]);

    static string Git(params string[] args) => Run("git", ["-c", "safe.directory=*", .. args]);

    static string Run(string file, params string[] args)
    {
        var start = new System.Diagnostics.ProcessStartInfo(file, args) { RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output : throw new InvalidOperationException($"{file} {string.Join(' ', args)} exited {process.ExitCode}");
    }

    static void Append(string variable, string text)
    {
        if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } path)
            File.AppendAllText(path, text);
    }

    // The newest ledgers overall, plus the newest from this branch and from main.
    static async Task<IReadOnlyList<Entry>> Ledger(string leg)
    {
        static string Env(string name) => Environment.GetEnvironmentVariable(name) ?? "";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("test-ledger");
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Env("GITHUB_TOKEN"));
            var api = $"{(Env("GITHUB_API_URL") is { Length: > 0 } url ? url : "https://api.github.com")}/repos/{Env("GITHUB_REPOSITORY")}";
            var branch = Env("GITHUB_HEAD_REF") is { Length: > 0 } head ? head : Env("GITHUB_REF_NAME");

            var listed = JsonNode.Parse(await http.GetStringAsync($"{api}/actions/artifacts?name=test-ledger-{leg}&per_page=100"))!;
            var artifacts = listed["artifacts"]!
                .AsArray()
                .Where(a => !(bool)a!["expired"]!)
                // A pull request from a fork can upload an artifact under this name. Never trust it.
                .Where(a => a!["workflow_run"] is { } run && (long?)run["head_repository_id"] is { } from && from == (long?)run["repository_id"])
                .OrderByDescending(a => (string)a!["created_at"]!, StringComparer.Ordinal)
                .Select(a => (Url: (string)a!["archive_download_url"]!, Branch: (string?)a["workflow_run"]!["head_branch"]))
                .ToList();
            var chosen = artifacts
                .Take(12)
                .Concat(artifacts.Where(a => a.Branch == branch).Take(4))
                .Concat(artifacts.Where(a => a.Branch == "main").Take(4))
                .Select(a => a.Url)
                .Distinct();

            var ledgers = await Task.WhenAll(chosen.Select(u => Download(http, u)));
            return [.. ledgers.SelectMany(l => l)];
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or NullReferenceException)
        {
            Console.WriteLine($"::warning::No test ledger, so every test runs: {e.Message}");
            return [];
        }
    }

    static async Task<IReadOnlyList<Entry>> Download(HttpClient http, string url)
    {
        try
        {
            // HttpClient drops the Authorization header on the redirect to blob storage, which would reject it.
            using var zip = new ZipArchive(new MemoryStream(await http.GetByteArrayAsync(url)));
            using var reader = new StreamReader(zip.GetEntry("ledger.json")!.Open());
            return
            [
                .. JsonNode.Parse(reader.ReadToEnd())!.AsArray()
                    .Select(e => new Entry((string)e!["key"]!, (string)e["unit"]!, DateTimeOffset.Parse((string)e["testedAt"]!, System.Globalization.CultureInfo.InvariantCulture))),
            ];
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Console.WriteLine($"::warning::Skipped an unreadable test ledger: {e.Message}");
            return [];
        }
    }
}

static class SelfTest
{
    public static int Run()
    {
        var failures = new List<string>();
        void Check(bool ok, string what)
        {
            if (!ok)
                failures.Add(what);
        }

        var files = new Dictionary<string, string>
        {
            ["global.json"] = "",
            ["docs/guide.md"] = "",
            [".github/workflows/ci.yml"] = "",
            [".github/workflows/other.yml"] = "",
            [".github/test-ledger/config.json"] = "",
            ["src/A/A.csproj"] = "<Project/>",
            ["src/A/A.cs"] = "",
            ["src/A/README.md"] = "",
            ["src/B/B.csproj"] = """<ProjectReference Include="..\A\A.csproj" />""",
            ["src/B/B.cs"] = "",
            ["src/C/C.csproj"] = "<Project/>",
            ["src/C/Linked.cs"] = "",
            ["src/C/Other.cs"] = "",
            ["src/C/Assets/x.bin"] = "",
            ["src/C/Directory.Build.props"] = "<Project/>",
            ["src/C/Nested/N.csproj"] = "<Project/>",
            ["src/C/Nested/N.cs"] = "",
            ["tests/N.Tests/N.Tests.csproj"] = "<ProjectReference Condition=\"true\" Include='../../src/C/Nested/N.csproj' />",
            ["tests/P.Tests/P.Tests.csproj"] = """<ProjectReference Include="$(SharedProject)" />""",
            ["tests/A.Tests/A.Tests.csproj"] = """<ProjectReference Include="../../src/A/A.csproj" />""",
            ["tests/A.Tests/T.cs"] = "",
            ["tests/B.Tests/B.Tests.csproj"] =
                """<ProjectReference Include="..\..\src\B\B.csproj" /><Compile Include="..\..\src\C\Linked.cs" /><None Include="..\..\src\C\Assets\*.bin" />""",
            ["tests/Scan.Tests/Scan.Tests.csproj"] = "<Project/>",
            ["tests/Scan.Tests/T.cs"] = """File.Exists("Repo.slnx")""",
        };
        string[] ignore = ["**/*.md", "docs/**", ".github/**"];
        string[] projects = [.. files.Keys.Where(f => f.EndsWith(".csproj"))];

        Dictionary<string, string> Keys(string? changed = null, IReadOnlyList<string>? scanReads = null, string sdk = "10")
        {
            var blobs = files.Keys.ToDictionary(f => f, f => f == changed ? "changed" : "original");
            var repository = Repository.Create(blobs, f => files[f]);
            return Core
                .SolutionUnits(projects, repository.References, n => n == "Scan.Tests" ? scanReads : null)
                .ToDictionary(
                    u => u.Name,
                    u => Core.Key([sdk], repository.Inputs(u, ignore, ".github/workflows/ci.yml").Select(f => KeyValuePair.Create(f, blobs[f])))
                );
        }
        string Affected(string changed, IReadOnlyList<string>? scanReads = null)
        {
            var before = Keys(null, scanReads);
            return string.Join(' ', Keys(changed, scanReads).Where(k => before[k.Key] != k.Value).Select(k => k.Key).Order(StringComparer.Ordinal));
        }

        const string All = "A.Tests B.Tests C N.Tests P.Tests Scan.Tests";
        void Affects(string changed, string expected, IReadOnlyList<string>? scanReads = null) =>
            Check(Affected(changed, scanReads) == expected, $"{changed}: expected [{expected}], got [{Affected(changed, scanReads)}]");

        Check(string.Join(' ', Keys().Keys.Order(StringComparer.Ordinal)) == All, "units are the tests plus the uncovered project");
        Affects("src/A/A.cs", "A.Tests B.Tests P.Tests", []);
        Affects("src/B/B.cs", "B.Tests P.Tests", []);
        Affects("src/C/Linked.cs", "B.Tests C P.Tests", []);
        Affects("src/C/Assets/x.bin", "B.Tests C P.Tests", []);
        Affects("src/C/Other.cs", "C P.Tests", []);
        Affects("tests/A.Tests/T.cs", "A.Tests P.Tests", []);
        Affects("global.json", All, []);
        Affects(".github/workflows/ci.yml", All, []);
        Affects(".github/test-ledger/config.json", All, []);
        Affects("docs/guide.md", "P.Tests", []);
        Affects("src/A/README.md", "P.Tests", []);
        Affects(".github/workflows/other.yml", "P.Tests", []);
        Affects("docs/guide.md", "P.Tests Scan.Tests");
        Affects("src/C/Other.cs", "C P.Tests Scan.Tests");
        Affects("docs/guide.md", "P.Tests", ["**", "!docs/**"]);
        Affects("src/C/Other.cs", "C P.Tests Scan.Tests", ["**", "!docs/**"]);
        Affects("src/C/Nested/N.cs", "N.Tests P.Tests", []);
        Affects("src/C/Directory.Build.props", "C N.Tests P.Tests", []);
        Check(Keys(sdk: "11").All(k => k.Value != Keys()[k.Key]), "the SDK is part of every key");

        var now = new DateTimeOffset(2026, 1, 10, 0, 0, 0, TimeSpan.Zero);
        bool Skips(string key, double ageDays) =>
            Core.Decide([("U", "k")], [new(key, "U", now.AddDays(-ageDays))], now, TimeSpan.FromDays(7))[0].PassedAt is not null;
        Check(Skips("k", 1), "a recent pass skips");
        Check(!Skips("other", 1), "another key does not skip");
        Check(!Skips("k", 7), "an old pass does not skip");
        Check(!Skips("k", -1), "a pass from the future does not skip");

        Check(Core.Matches("**/*.md", "README.md") && Core.Matches("**/*.md", "a/b/c.md") && !Core.Matches("*.md", "a/b.md"), "globs");
        Check(Core.HasOpaqueImport("""<Import Project="..\shared.projitems" Label="Shared" />"""), "an import of another kind is opaque");
        foreach (var import in new[] { "a.props.xml", "a.props/b.proj", "a.props-old", "a.props$(Suffix)" })
            Check(Core.HasOpaqueImport($"""<Import Label="x > y" Project="{import}" />"""), $"{import} is opaque");
        Check(
            !Core.HasOpaqueImport("""<Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))" />"""),
            "importing the build file above is not opaque"
        );
        Check(!Core.HasOpaqueImport("""<Import Project="$(X)../a.props" /><!-- <Import Project="b.xml" /> -->"""), "a props import is not opaque");
        Check(Core.Normalize("a/../../b") is null, "a path above the repository is not an input");

        foreach (var failure in failures)
            Console.Error.WriteLine($"FAIL {failure}");
        Console.WriteLine(failures.Count == 0 ? "selftest passed" : $"selftest: {failures.Count} failed");
        return failures.Count == 0 ? 0 : 1;
    }
}
