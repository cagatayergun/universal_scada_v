using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.ResponseCompression; // Sýkýþtýrma için gerekli
using Microsoft.IdentityModel.Tokens;
using System.Text;
using System.Text.Json.Serialization;
using TekstilScada.WebAPI.Hubs;
using TekstilScada.WebAPI.Services;

var builder = WebApplication.CreateBuilder(args);

// --- 1. VERÝTABANI BAÐLANTISI ---
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (!string.IsNullOrEmpty(connectionString))
{
    TekstilScada.Core.AppConfig.SetConnectionString(connectionString);
}

builder.Services.AddScoped<TekstilScada.WebAPI.Repositories.CentralFactoryRepository>();
builder.Services.AddScoped<TekstilScada.WebAPI.Repositories.CentralAuthRepository>();
builder.Services.AddScoped<TekstilScada.WebAPI.Repositories.AiRepository>();
builder.Services.AddHttpClient<TekstilScada.WebAPI.Services.VertexScadaOrchestrator>();
// --- API ÖNBELLEK VE ARKA PLAN SERVÝSLERÝ ---
builder.Services.AddMemoryCache(); // ?? API RAM Hafýza Altyapýsý
builder.Services.AddHostedService<ApiDashboardCacheWarmerService>(); // ?? 7/24 Canlý Kalan API Önbellek Isýtýcýsý

// --- 2. TEMEL SERVÝSLER ---
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// ============================================================
// PERFORMANS: Sýkýþtýrma Servisini Ekle (Geliþtirildi)
// ============================================================
builder.Services.AddResponseCompression(opts =>
{
    // "application/octet-stream" MIME tipi SignalR binary verileri (MessagePack/Binary) için kritik önemdedir.
    opts.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(
        new[] { "application/octet-stream", "application/json" });
});

// ============================================================
// SignalR Hýz ve Devasa Paket Limit Ayarlarý
// ============================================================
builder.Services.AddSignalR(hubOptions =>
{
    // Varsayýlan 32KB olan limiti 10MB'a çýkarýyoruz.
    // Bu sayede Gateway'den gelen büyük raporlar ve batch loglarý baðlantýyý asla koparmaz.
    hubOptions.MaximumReceiveMessageSize = 10 * 1024 * 1024;
    hubOptions.EnableDetailedErrors = true;
})
.AddJsonProtocol(options =>
{
    options.PayloadSerializerOptions.NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals;
    options.PayloadSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
    options.PayloadSerializerOptions.PropertyNameCaseInsensitive = true;
    options.PayloadSerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
});

// ============================================================
// --- 3. JWT KÝMLÝK DOÐRULAMA ---
// ============================================================
var jwtIssuer = builder.Configuration["Jwt:Issuer"];
var jwtAudience = builder.Configuration["Jwt:Audience"];
var jwtKey = builder.Configuration["Jwt:Key"] ?? throw new InvalidOperationException("Jwt:Key is missing");

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = jwtIssuer,
        ValidAudience = jwtAudience,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey))
    };
});

builder.Services.AddAuthorization();

// --- 4. CORS POLÝTÝKASI ---
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll",
        builder =>
        {
            builder.AllowAnyOrigin()
                   .AllowAnyMethod()
                   .AllowAnyHeader();
        });
});

var app = builder.Build();

// =================================================================
// MIDDLEWARE (AKIÞ) SIRALAMASI - ?? PERFORMANS ÝÇÝN DÜZENLENDÝ
// =================================================================
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();
app.UseCors("AllowAll");

// ?? KESÝN DÜZELTME: Sýkýþtýrma (Compression) hattýn baþýna alýndý.
// Bu sayede altýndaki WebSockets, Auth ve Controller yanýtlarýnýn tümünü yakalayýp sýkýþtýrabilir.
app.UseResponseCompression();

app.UseWebSockets();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapHub<ScadaHub>("/scadaHub");

app.Run();