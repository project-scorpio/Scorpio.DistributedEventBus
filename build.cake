///////////////////////////////////////////////////////////////////////////////
// ARGUMENTS
///////////////////////////////////////////////////////////////////////////////
#load "./build/index.cake"

var target = Argument("target", "Default");
var service = new BuildService(Context);

///////////////////////////////////////////////////////////////////////////////
// TASKS
///////////////////////////////////////////////////////////////////////////////
Task("Clean")
    .Does(() =>
    {
        service.Clean();
    });

Task("Build")
    .IsDependentOn("Clean")
    .WithCriteria(() => service.Context.Environment.IsLocalBuild)
    .Does(() =>
    {
        service.Build();
    });

Task("Test")
    .IsDependentOn("Build")
    .WithCriteria(() => service.Context.Environment.IsLocalBuild)
    .Does(() =>
    {
        service.Test();
        service.GenerateReports();
        service.OpenCoverageReport();
    });

Task("Sonar")
    .IsDependentOn("Clean")
    .WithCriteria(() => service.Context.Environment.IsRunningOnCI)
    .Does(() =>
    {
        service.Sonar();
        service.GenerateReports();
    });

Task("Package")
    .IsDependentOn("Sonar")
    .WithCriteria(() => service.Context.Environment.IsPublish)
    .Does(() =>
    {
        service.Package();
    });

Task("Publish")
    .IsDependentOn("Package")
    .WithCriteria(() => service.Context.Environment.IsPublish)
    .Does(() =>
    {
        service.Publish();
    });

Task("Default")
    .IsDependentOn("Test")
    .IsDependentOn("Sonar")
    .IsDependentOn("Package")
    .IsDependentOn("Publish");

RunTarget(target);
