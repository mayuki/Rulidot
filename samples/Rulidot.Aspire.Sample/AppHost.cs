// Aspire with no Docker: UseRulidotContainers() runs the AppHost's containers on Rulidot, each in a Linux micro-VM in
// this process, and gives Aspire's orchestrator (DCP) Rulidot's docker command. Nothing else to install or start.
//
//   aspire run          # dotnet run hands over to it
//   bin/Debug/net10.0/Rulidot.Aspire.Sample --DcpPublisher:CliPath=<the Aspire CLI's dcp> --DcpPublisher:DashboardPath=<its dashboard>
//
// Images are linux/arm64 (most official ones are); these come from Docker Hub, which limits anonymous pulls (log in
// with `docker login`, whose credentials are read, or use a mirror). The containers stop with the AppHost.
var builder = DistributedApplication.CreateBuilder(args);
builder.UseRulidotContainers();

var cache = builder.AddRedis("cache");
builder.AddContainer("web", "nginx", "alpine")
    .WithHttpEndpoint(targetPort: 80)
    .WithReference(cache)
    .WaitFor(cache);

builder.Build().Run();
