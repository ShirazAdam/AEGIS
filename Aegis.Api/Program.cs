using Aegis.ExecutionGraph;
using Aegis.Persistence;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("ExecutionGraph");

if (args.Contains("--migrate-execution-graph", StringComparer.OrdinalIgnoreCase))
{
    if (string.IsNullOrWhiteSpace(connectionString))
    {
        throw new InvalidOperationException(
            "Set ConnectionStrings:ExecutionGraph before running the graph migration command.");
    }

    await new SqlServerExecutionGraphMigrator(connectionString).MigrateAsync();
    return;
}

builder.Services.AddSingleton<IExecutionGraph>(_ =>
    new SqlServerExecutionGraph(connectionString
        ?? throw new InvalidOperationException("Set ConnectionStrings:ExecutionGraph to enable graph storage.")));

var app = builder.Build();

app.MapGet("/", () => "Hello World!");

app.Run();
