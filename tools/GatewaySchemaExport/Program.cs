using HotChocolate.Execution;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pulsas.Gateway.ApiService;

if (args is not ["--write" or "--check", var path])
{
    Console.Error.WriteLine("Usage: GatewaySchemaExport <--write|--check> <schema.graphql>");
    return 2;
}

await using var app = GatewayApplication.Build(
    new WebApplicationOptions { EnvironmentName = Environments.Development },
    builder =>
    {
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Gateway:EnableReceptionReads"] = "true",
                ["Gateway:CursorSigningKey"] = Convert.ToBase64String(new byte[32]),
                ["ConnectionStrings:pulsas"] = "Host=127.0.0.1;Database=unused",
            }
        );
        builder.Logging.ClearProviders();
    }
);
var executor = await app.Services.GetRequiredService<IRequestExecutorProvider>().GetExecutorAsync();
var sdl = executor.Schema.ToString().ReplaceLineEndings("\n").TrimEnd() + "\n";

if (args[0] == "--write")
{
    await File.WriteAllTextAsync(path, sdl);
    return 0;
}

if (File.Exists(path) && (await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n") == sdl)
{
    return 0;
}

Console.Error.WriteLine(
    $"Gateway schema is stale or missing: {path}. Run the exporter with --write."
);
return 1;
