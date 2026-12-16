using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Scalar.AspNetCore;

namespace LANCommander.Radar;

/// <summary>
/// The OpenAPI document of the public HTTP API and Scalar's reference page for it. Only the
/// listing, federation and health endpoints go in: the game endpoints (TribesNext, OpenRCT2) speak
/// what the games expect, and sign-in and the pages aren't an API.
/// </summary>
public static class ApiDocs
{
    public const string DocumentName = "v1";
    public const string DocumentPath = "/openapi/{documentName}.json";
    public const string ReferencePath = "/api/docs";

    private static readonly string[] DocumentedPrefixes = ["api/v1/", "federation/v1/", "health"];

    public static IServiceCollection AddRadarOpenApi(this IServiceCollection services) =>
        services.AddOpenApi(DocumentName, options =>
        {
            options.ShouldInclude = description =>
                description.RelativePath is { } path
                && DocumentedPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info = new OpenApiInfo
                {
                    Title = "LANCommander Radar",
                    Version = typeof(ApiDocs).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
                    Description = "The public, read-only HTTP API of a Radar node: the server listings it holds, " +
                        "and the signed data federation peers pull from it. Responses may be cached for " +
                        "`Radar:HttpCacheSeconds`, and each address is limited to `Radar:Site:RequestsPerMinute`.",
                };

                return Task.CompletedTask;
            });

            // Radar's endpoints write enums as names (RadarHosting.Json), which the schema
            // generator can't see, since they're given per endpoint rather than app-wide.
            options.AddSchemaTransformer((schema, context, _) =>
            {
                var type = Nullable.GetUnderlyingType(context.JsonTypeInfo.Type) ?? context.JsonTypeInfo.Type;

                if (type.IsEnum)
                {
                    schema.Type = JsonSchemaType.String;
                    schema.Format = null;
                    schema.Enum = [.. Enum.GetNames(type).Select(name => (JsonNode)JsonValue.Create(name))];
                }
                // The web defaults read numbers from strings too, so numbers come out as
                // "integer or numeric string". Radar only ever writes them as numbers.
                else if (schema.Type is { } t
                    && (t.HasFlag(JsonSchemaType.Integer) || t.HasFlag(JsonSchemaType.Number))
                    && t.HasFlag(JsonSchemaType.String))
                {
                    schema.Type = t & ~JsonSchemaType.String;
                    schema.Pattern = null;
                }

                return Task.CompletedTask;
            });
        });

    public static IEndpointRouteBuilder MapRadarOpenApi(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapOpenApi(DocumentPath);

        endpoints.MapScalarApiReference(ReferencePath, options =>
        {
            options
                .WithTitle("LANCommander Radar API")
                .WithOpenApiRoutePattern(DocumentPath);

            // Just the reference: no toolbar (it advertises Scalar's hosting), no AI chat (it needs
            // a Scalar key outside localhost), and nothing reported back to Scalar.
            options.ShowDeveloperTools = DeveloperToolsVisibility.Never;
            options.Agent = new ScalarAgentOptions { Disabled = true };
            options.Telemetry = false;
            options.DotNetFlag = false;
        });

        return endpoints;
    }
}
