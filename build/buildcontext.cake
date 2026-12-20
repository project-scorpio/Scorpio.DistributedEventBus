public class BuildContext
{
    public BuildContext(ICakeContext context)
    {
        Context = context;
        Environment = new BuildEnvironment(context);
        Version = new BuildVersion(this);
        Solutions = Context.GetFiles("./**/*.sln");
        SourceProjects = Context.GetFiles("./src/**/*.csproj");
        TestProjects = Context.GetFiles("./test/**/*.csproj");
        ArtifactsPath = Context.Directory("./artifacts");
        TestResultsPath = Context.Directory("./TestResults");
        CoverageReportsPath = Context.Directory("./.coverreports");
    }

    public ICakeContext Context { get; }

    public BuildVersion Version { get; }

    public BuildEnvironment Environment { get; }

    public FilePathCollection Solutions { get; }

    public FilePathCollection SourceProjects { get; }

    public FilePathCollection TestProjects { get; }

    public DirectoryPath ArtifactsPath { get; }

    public DirectoryPath TestResultsPath { get; }

    public DirectoryPath CoverageReportsPath { get; }
}

public class BuildEnvironment
{
    private const string GitHubBranchPrefix = "refs/heads/";
    private const string GitHubTagPrefix = "refs/tags/";
    private const string GitHubPullRequestPrefix = "refs/pull/";

    private readonly ICakeContext _context;
    private readonly BuildSystem _buildSystem;
    private readonly IAppVeyorProvider _appVeyor;

    public BuildEnvironment(ICakeContext context)
    {
        _context = context;
        _buildSystem = context.BuildSystem();
        _appVeyor = _buildSystem.AppVeyor;
    }

    public bool IsLocalBuild => !IsRunningOnCI;

    public bool IsRunningOnAppVeyor => _buildSystem.IsRunningOnAppVeyor;

    public bool IsRunningOnGitHubActions => string.Equals(
        GetEnvironmentVariable("GITHUB_ACTIONS"),
        "true",
        StringComparison.OrdinalIgnoreCase);

    public bool IsRunningOnCI => IsRunningOnAppVeyor || IsRunningOnGitHubActions;

    public string Configuration => _context.Argument("configuration", IsLocalBuild ? "Debug" : "Release");

    public bool IsRelease
    {
        get
        {
            if (IsRunningOnAppVeyor)
            {
                return _appVeyor.Environment.Repository.Tag.IsTag;
            }

            return IsRunningOnGitHubActions
                && GetEnvironmentVariable("GITHUB_REF").StartsWith(GitHubTagPrefix, StringComparison.Ordinal);
        }
    }

    public bool IsPullRequest
    {
        get
        {
            if (IsRunningOnAppVeyor)
            {
                return _appVeyor.Environment.PullRequest.IsPullRequest;
            }

            if (!IsRunningOnGitHubActions)
            {
                return false;
            }

            return string.Equals(GetEnvironmentVariable("GITHUB_EVENT_NAME"), "pull_request", StringComparison.OrdinalIgnoreCase)
                || string.Equals(GetEnvironmentVariable("GITHUB_EVENT_NAME"), "pull_request_target", StringComparison.OrdinalIgnoreCase)
                || GetEnvironmentVariable("GITHUB_REF").StartsWith(GitHubPullRequestPrefix, StringComparison.Ordinal);
        }
    }

    public int PullRequestKey
    {
        get
        {
            if (IsRunningOnAppVeyor)
            {
                return _appVeyor.Environment.PullRequest.Number;
            }

            if (!IsRunningOnGitHubActions)
            {
                return 0;
            }

            var gitHubRef = GetEnvironmentVariable("GITHUB_REF");
            if (!gitHubRef.StartsWith(GitHubPullRequestPrefix, StringComparison.Ordinal))
            {
                return 0;
            }

            var remainder = gitHubRef.Substring(GitHubPullRequestPrefix.Length);
            var separator = remainder.IndexOf('/');
            var numberText = separator >= 0 ? remainder.Substring(0, separator) : remainder;
            int number;
            return int.TryParse(
                numberText,
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out number)
                ? number
                : 0;
        }
    }

    public string Branch
    {
        get
        {
            if (IsRunningOnAppVeyor)
            {
                return _appVeyor.Environment.Repository.Branch ?? string.Empty;
            }

            if (!IsRunningOnGitHubActions)
            {
                return string.Empty;
            }

            if (IsPullRequest)
            {
                return GetEnvironmentVariable("GITHUB_HEAD_REF");
            }

            var gitHubRef = GetEnvironmentVariable("GITHUB_REF");
            return gitHubRef.StartsWith(GitHubBranchPrefix, StringComparison.Ordinal)
                ? gitHubRef.Substring(GitHubBranchPrefix.Length)
                : string.Empty;
        }
    }

    public string BaseBranch
    {
        get
        {
            if (!IsRunningOnGitHubActions || !IsPullRequest)
            {
                return string.Empty;
            }

            return GetEnvironmentVariable("GITHUB_BASE_REF");
        }
    }

    public bool IsDaily
    {
        get
        {
            if (IsRunningOnAppVeyor)
            {
                return string.Equals(
                    _appVeyor.Environment.Repository.Branch ?? string.Empty,
                    "dev",
                    StringComparison.OrdinalIgnoreCase);
            }

            // Pull requests never publish, including PRs targeting the dev branch.
            return IsRunningOnGitHubActions
                && !IsPullRequest
                && string.Equals(Branch, "dev", StringComparison.OrdinalIgnoreCase);
        }
    }

    // Pull requests never publish packages, including PRs targeting the dev branch.
    public bool IsPublish => !IsPullRequest && (IsRelease || IsDaily);

    public int BuildNumber
    {
        get
        {
            if (IsRunningOnAppVeyor)
            {
                return _appVeyor.Environment.Build.Number;
            }

            if (!IsRunningOnGitHubActions)
            {
                return Util.CreateStamp();
            }

            int number;
            if (!int.TryParse(
                    GetEnvironmentVariable("GITHUB_RUN_NUMBER"),
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out number)
                || number <= 0)
            {
                throw new CakeException("GITHUB_RUN_NUMBER must be a positive integer when running on GitHub Actions.");
            }

            return number;
        }
    }

    public IAppVeyorProvider AppVeyor => _appVeyor;

    public BuildSystem BuildSystem => _buildSystem;

    private string GetEnvironmentVariable(string name)
    {
        return (_context.EnvironmentVariable(name) ?? string.Empty).Trim();
    }
}
