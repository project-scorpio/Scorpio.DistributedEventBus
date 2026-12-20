using System.Globalization;
using System.Xml;

public class PackageVersion
{
    private readonly int _major;
    private readonly int _minor;
    private readonly int _patch;
    private readonly string _suffix;

    public PackageVersion(XmlDocument document, string packageId, string propertyPrefix)
    {
        PackageId = packageId;
        _major = ReadInt(document, propertyPrefix + "VersionMajor");
        _minor = ReadInt(document, propertyPrefix + "VersionMinor");
        _patch = ReadInt(document, propertyPrefix + "VersionPatch");
        _suffix = ReadString(document, propertyPrefix + "VersionSuffix");
    }

    public string PackageId { get; }

    public string GetVersionPrefix() => $"{_major}.{_minor}.{_patch}";

    // Tag builds keep the checked-in suffix; CI "dev" builds add -dev.<build>.
    public string GetVersionSuffix(bool isDaily, int buildNumber)
    {
        var suffix = string.IsNullOrWhiteSpace(_suffix) ? string.Empty : _suffix;
        if (!isDaily)
        {
            return suffix;
        }

        return string.IsNullOrEmpty(suffix) ? $"dev.{buildNumber}" : $"{suffix}-dev.{buildNumber}";
    }

    public string GetVersion(bool isDaily, int buildNumber)
    {
        var suffix = GetVersionSuffix(isDaily, buildNumber);
        return string.IsNullOrEmpty(suffix) ? GetVersionPrefix() : $"{GetVersionPrefix()}-{suffix}";
    }

    private static int ReadInt(XmlDocument document, string propertyName)
    {
        var value = ReadString(document, propertyName);
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result))
        {
            throw new CakeException($"Version property '{propertyName}' must be an integer.");
        }
        return result;
    }

    private static string ReadString(XmlDocument document, string propertyName)
    {
        var node = document.DocumentElement?.SelectSingleNode("/Project/PropertyGroup/" + propertyName);
        if (node == null)
        {
            throw new CakeException($"Version property '{propertyName}' was not found in versions.props.");
        }
        return node.InnerText.Trim();
    }
}

public class BuildVersion
{
    public BuildVersion(BuildContext context)
    {
        var versionFile = context.Context.File("./versions.props");
        var document = new XmlDocument();
        document.Load(versionFile.Path.FullPath);

        DistributedEventBus = new PackageVersion(document, "Scorpio.DistributedEventBus", "ScorpioDistributedEventBus");
        BuildNumber = context.Environment.BuildNumber;
    }

    public PackageVersion DistributedEventBus { get; }

    public int BuildNumber { get; }

    public string GetDistributedEventBusVersion(bool isDaily) => DistributedEventBus.GetVersion(isDaily, BuildNumber);
}
