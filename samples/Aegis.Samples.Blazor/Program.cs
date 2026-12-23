using System.Net;
using Aegis.Samples.Blazor;
using Aegis.Samples.Contracts;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 5181));
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddHttpClient<SampleApi>(client => client.BaseAddress = new Uri("http://127.0.0.1:5180/"));
var app = builder.Build();
app.Use(async (context, next) =>
{
    if (context.Request.Host.Host is not ("127.0.0.1" or "localhost") ||
        (context.Connection.RemoteIpAddress is { } remote && !IPAddress.IsLoopback(remote)))
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    await next(context);
});
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();
