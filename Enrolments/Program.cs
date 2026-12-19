using CoreWCF.Configuration;
using Training;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.IdentityModel.Tokens;
using Microsoft.AspNetCore.Authentication.JwtBearer;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(k => k.ConfigureEndpointDefaults(e => e.Protocols = HttpProtocols.Http1));
builder.WebHost.UseUrls(builder.Configuration["Listen"] ?? "http://127.0.0.1:5101");
builder.Services.AddSingleton(Rules.Load());
builder.Services.AddSingleton<Register>();
builder.Services.AddServiceModelServices();
builder.Services.AddTransient(sp => new AvailabilityService(sp.GetRequiredService<Register>()));
builder.Services.AddSingleton<Feed>();
builder.Services.AddGrpcClient<Seats.SeatsClient>(o =>
    o.Address = new Uri(builder.Configuration["CapacityUrl"] ?? "http://127.0.0.1:5102"));
var key = Convert.FromBase64String(builder.Configuration["SigningKey"] ?? throw new Exception("SigningKey required"));
if (key.Length < 32) throw new Exception("Use a 256-bit key or longer");
builder.Services.AddAuthentication("Bearer").AddJwtBearer(o =>
{
    o.MapInboundClaims = false;
    o.IncludeErrorDetails = false;
    o.TokenValidationParameters = new TokenValidationParameters {
        ValidateIssuerSigningKey = true, IssuerSigningKey = new SymmetricSecurityKey(key),
        ValidAlgorithms = ["HS256"], ValidateLifetime = true, ClockSkew = TimeSpan.Zero,
        ValidateIssuer = true, ValidIssuer = "training", ValidateAudience = true, ValidAudience = "enrolments",
        RoleClaimType = "role"
    };
});
builder.Services.AddAuthorizationBuilder().AddPolicy("admin", p => p.RequireRole("Administrator"));
var app = builder.Build();
app.UseExceptionHandler(b => b.Run(async c => {
    c.Response.StatusCode = 500;
    await c.Response.WriteAsJsonAsync(new { error = "Unexpected server error" });
}));
app.UseStatusCodePages(c => c.HttpContext.Response.WriteAsJsonAsync(new {
    error = Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(c.HttpContext.Response.StatusCode)
}));
app.UseAuthentication();
app.UseAuthorization();
app.UseWebSockets();
app.UseServiceModel(s => s.AddService<AvailabilityService>()
    .AddServiceEndpoint<AvailabilityService,IAvailability>(new CoreWCF.BasicHttpBinding(), "/soap"));
app.MapGet("/openapi.json", () => Results.File(Path.Combine(AppContext.BaseDirectory, "openapi.json"), "application/json"));
app.MapGet("/ready", async (Register r, Rules rules) => {
    try { await r.Read(rules.Resources.Keys.First()); return Results.Ok(); }
    catch { return Results.StatusCode(503); }
});
var api = app.MapGroup("/enrolments").RequireAuthorization();
api.MapPost("", (Create body, Register r) => r.Handle(create:body));
api.MapGet("/{id}", (string id, Register r) => r.Handle(id));
api.MapPut("/{id}", (string id, Edit body, Register r) => r.Handle(id, edit:body)).RequireAuthorization("admin");
api.MapDelete("/{id}", (string id, Register r) => r.Handle(id, cancel:true)).RequireAuthorization("admin");
app.MapGet("/ws", (HttpContext c, Feed feed) => feed.Connect(c)).RequireAuthorization();
app.Run();
