using System.Globalization;
using System.Linq;

public class BuildService
{
    private const string DefaultNuGetSource = "https://www.myget.org/F/project-scorpio/api/v2/package";
    private const string SonarProjectKey = "project-scorpio_Scorpio.DistributedEventBus";

    private readonly ICakeContext _cakeContext;
    private readonly BuildContext _context;

    internal BuildContext Context => _context;

    public BuildService(ICakeContext context)
    {
        _cakeContext = context;
        _context = new BuildContext(context);
    }

    public void Clean()
    {
        _cakeContext.Information("Begin clean solution");
        _cakeContext.CleanDirectories("./src/**/bin");
        _cakeContext.CleanDirectories("./src/**/obj");
        _cakeContext.CleanDirectories("./test/**/bin");
        _cakeContext.CleanDirectories("./test/**/obj");
        CleanDirectoryIfExists(_context.ArtifactsPath);
        CleanDirectoryIfExists(_context.TestResultsPath);
        CleanDirectoryIfExists(_context.CoverageReportsPath);
    }

    public void Build()
    {
        var settings = new DotNetBuildSettings
        {
            Configuration = _context.Environment.Configuration,
            MSBuildSettings = CreateMsBuildSettings()
        };

        // Build projects directly instead of through the solution. A sibling
        // ProjectReference outside the solution directory does not reliably
        // inherit Configuration=Release from a solution build, which would
        // make a Release build of this repository compile the local Core
        // dependency with its default Debug configuration.
        foreach (var project in _context.SourceProjects)
        {
            _cakeContext.DotNetBuild(project.FullPath, settings);
        }

        foreach (var project in _context.TestProjects)
        {
            _cakeContext.DotNetBuild(project.FullPath, settings);
        }
    }

    public void Test()
    {
        CleanDirectoryIfExists(_context.TestResultsPath);
        CleanDirectoryIfExists(_context.CoverageReportsPath);

        var settings = new DotNetTestSettings
        {
            Configuration = _context.Environment.Configuration,
            NoBuild = true,
            Framework = "net10.0",
            ArgumentCustomization = args => args
                .Append("--settings").AppendQuoted("./coverlet.runsettings")
                .Append("--collect").AppendQuoted("XPlat Code Coverage")
                .Append("--results-directory").AppendQuoted(_context.TestResultsPath.FullPath)
        };

        // Test projects directly: this repository intentionally has no solution
        // file, so the test list is the single source of truth.
        foreach (var project in _context.TestProjects)
        {
            _cakeContext.DotNetTest(project.FullPath, settings);
        }
    }

    public void GenerateReports()
    {
        var reports = _cakeContext.GetFiles("./TestResults/**/coverage.opencover.xml");
        if (!reports.Any())
        {
            throw new CakeException("No OpenCover coverage reports were produced under ./TestResults.");
        }

        CleanDirectoryIfExists(_context.CoverageReportsPath);
        var reportList = string.Join(";", reports.Select(report => report.FullPath));

        var arguments = new ProcessArgumentBuilder();
        arguments.Append("tool").Append("run").Append("reportgenerator").Append("--");
        arguments.AppendQuoted("-reports:" + reportList);
        arguments.Append("-targetdir:.coverreports");
        arguments.Append("-reporttypes:Html");
        // Include only the two assemblies owned by this repository.
        arguments.Append("-assemblyfilters:+Scorpio.DistributedEventBus;+Scorpio.DistributedEventBus.RabbitMQ");
        arguments.Append("-verbosity:Info");
        RunTool("dotnet", arguments, "ReportGenerator");
    }

    public void OpenCoverageReport()
    {
        if (!_cakeContext.Argument("openCoverage", true))
        {
            _cakeContext.Information("Coverage browser opening is disabled (--openCoverage=false).");
            return;
        }

        var index = _context.CoverageReportsPath.CombineWithFilePath("index.html").MakeAbsolute(_cakeContext.Environment.WorkingDirectory);
        if (!_cakeContext.FileExists(index))
        {
            throw new CakeException($"Coverage report was not generated at '{index}'.");
        }

        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = index.FullPath,
            UseShellExecute = true
        });
    }

    public void Sonar()
    {
        if (string.IsNullOrWhiteSpace(_cakeContext.EnvironmentVariable("SONAR_TOKEN")))
        {
            _cakeContext.Warning("Skipping Sonar analysis because SONAR_TOKEN is not set.");
            Build();
            Test();
            return;
        }

        var beginArguments = CreateSonarBeginArguments();
        RunTool("dotnet", beginArguments, "SonarScanner begin");
        Build();
        Test();

        var endArguments = new ProcessArgumentBuilder();
        endArguments.Append("tool").Append("run").Append("dotnet-sonarscanner").Append("--").Append("end");
        RunTool("dotnet", endArguments, "SonarScanner end");
    }

    public void Package()
    {
        var msbuildSettings = CreateMsBuildSettings()
            .WithProperty("IncludeSymbols", "true")
            .WithProperty("SymbolPackageFormat", "snupkg");

        var settings = new DotNetPackSettings
        {
            Configuration = _context.Environment.Configuration,
            OutputDirectory = _context.ArtifactsPath,
            NoBuild = true,
            NoRestore = true,
            MSBuildSettings = msbuildSettings
        };

        foreach (var project in _context.SourceProjects)
        {
            _cakeContext.DotNetPack(project.FullPath, settings);
        }

        var packages = _cakeContext.GetFiles("./artifacts/*.nupkg");
        if (!packages.Any())
        {
            throw new CakeException("No packages were produced under ./artifacts.");
        }

        var isDaily = _context.Environment.IsDaily;
        _cakeContext.Information($"Packaged {_context.Version.DistributedEventBus.PackageId} {_context.Version.GetDistributedEventBusVersion(isDaily)}");
    }

    public void Publish()
    {
        var apiKey = GetEnvironmentValue("NUGET_API_KEY", "NugetApiKey");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new CakeException("NUGET_API_KEY (or NugetApiKey) is required to publish packages.");
        }

        var source = GetEnvironmentValue("NUGET_SOURCE", "NugetPushUrl") ?? DefaultNuGetSource;
        var symbolSource = GetEnvironmentValue("NUGET_SYMBOL_SOURCE", "SymbolsPushUrl") ?? source;

        var packages = _cakeContext.GetFiles("./artifacts/*.nupkg")
            .Where(file => !file.FullPath.EndsWith(".symbols.nupkg", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var symbols = _cakeContext.GetFiles("./artifacts/*.snupkg").ToArray();

        if (packages.Length == 0)
        {
            throw new CakeException("No .nupkg files were found under ./artifacts.");
        }

        foreach (var package in packages)
        {
            PushPackage(package, source, apiKey);
        }

        foreach (var symbol in symbols)
        {
            PushPackage(symbol, symbolSource, apiKey);
        }
    }

    private void PushPackage(FilePath file, string source, string apiKey)
    {
        _cakeContext.Information($"Publishing {file.GetFilename()} to {source}");
        var arguments = new ProcessArgumentBuilder();
        arguments.Append("nuget").Append("push").AppendQuoted(file.FullPath);
        arguments.Append("--source").AppendQuoted(source);
        arguments.Append("--api-key").AppendQuotedSecret(apiKey);
        arguments.Append("--skip-duplicate");
        RunTool("dotnet", arguments, "dotnet nuget push");
    }

    private ProcessArgumentBuilder CreateSonarBeginArguments()
    {
        var arguments = new ProcessArgumentBuilder();
        arguments.Append("tool").Append("run").Append("dotnet-sonarscanner").Append("--").Append("begin");
        arguments.Append("/k:" + SonarProjectKey);
        arguments.Append("/o:project-scorpio");
        arguments.Append("/d:sonar.host.url=https://sonarcloud.io");
        // SONAR_TOKEN is already in the environment and is intentionally never placed on the command line.
        arguments.Append("/d:sonar.cs.opencover.reportsPaths=TestResults/**/coverage.opencover.xml");
        arguments.Append("/d:sonar.exclusions=**/bin/**,**/obj/**,**/artifacts/**,**/TestResults/**,**/.coverreports/**,**/.dotnet/**,**/tools/**");
        // Build scripts are CI tooling, not product code with .NET coverage.
        arguments.Append("/d:sonar.coverage.exclusions=**/build.ps1,**/build.sh,**/build.cmd");

        if (_context.Environment.IsPullRequest)
        {
            arguments.Append("/d:sonar.pullrequest.key=" + _context.Environment.PullRequestKey.ToString(CultureInfo.InvariantCulture));
            if (_context.Environment.IsRunningOnGitHubActions)
            {
                // Setting any sonar.pullrequest.* parameter manually disables the scanner's
                // GitHub Actions auto-detection, so provide the branch and base explicitly.
                if (!string.IsNullOrWhiteSpace(_context.Environment.Branch))
                {
                    arguments.Append("/d:sonar.pullrequest.branch=" + _context.Environment.Branch);
                }
                if (!string.IsNullOrWhiteSpace(_context.Environment.BaseBranch))
                {
                    arguments.Append("/d:sonar.pullrequest.base=" + _context.Environment.BaseBranch);
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(_context.Environment.Branch)
            && !string.Equals(_context.Environment.Branch, "main", StringComparison.OrdinalIgnoreCase))
        {
            // A push to main is the project's main-branch analysis. Passing
            // sonar.branch.name=main would turn it into a short-lived branch
            // (and, on first analysis, leave the project's default named master).
            arguments.Append("/d:sonar.branch.name=" + _context.Environment.Branch);
        }

        return arguments;
    }

    private DotNetMSBuildSettings CreateMsBuildSettings()
    {
        var isDaily = _context.Environment.IsDaily;
        var buildNumber = _context.Version.BuildNumber;

        return new DotNetMSBuildSettings()
            .WithProperty("ScorpioDistributedEventBusVersionSuffix", _context.Version.DistributedEventBus.GetVersionSuffix(isDaily, buildNumber))
            .WithProperty("ScorpioDistributedEventBusVersionBuild", buildNumber.ToString(CultureInfo.InvariantCulture));
    }

    private void CleanDirectoryIfExists(DirectoryPath path)
    {
        if (_cakeContext.DirectoryExists(path))
        {
            _cakeContext.CleanDirectory(path);
        }
    }

    private string GetEnvironmentValue(string primaryName, string legacyName)
    {
        var value = _cakeContext.EnvironmentVariable(primaryName);
        if (string.IsNullOrWhiteSpace(value))
        {
            value = _cakeContext.EnvironmentVariable(legacyName);
        }
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private void RunTool(string executable, ProcessArgumentBuilder arguments, string description)
    {
        _cakeContext.Information($"Running {description}");
        var exitCode = _cakeContext.StartProcess(executable, new ProcessSettings { Arguments = arguments });
        if (exitCode != 0)
        {
            throw new CakeException($"{description} failed with exit code {exitCode}.");
        }
    }
}
