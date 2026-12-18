using BalanceEmailer.Data;
using BalanceEmailer.Endpoints;
using BalanceEmailer.Options;
using BalanceEmailer.Services;
using BalanceEmailer.Tasks;
using BalanceEmailer.Tasks.Workers;
using BalanceEmailer.Triggers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddMemoryCache();

builder.Services.Configure<CoreOptions>(builder.Configuration);
builder.Services.Configure<SapOptions>(builder.Configuration.GetSection(SapOptions.SectionName));
builder.Services.Configure<SafetyOptions>(builder.Configuration.GetSection(SafetyOptions.SectionName));
builder.Services.Configure<EmailTemplateOptions>(builder.Configuration.GetSection(EmailTemplateOptions.SectionName));
builder.Services.Configure<TaskOptions>(builder.Configuration.GetSection(TaskOptions.SectionName));

builder.Services.AddOptions<DatabaseOptions>()
    .Bind(builder.Configuration.GetSection(DatabaseOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IPostConfigureOptions<DatabaseOptions>, DatabaseOptionsPostConfigure>();
builder.Services.AddSingleton<IValidateOptions<DatabaseOptions>, DatabaseOptionsValidator>();

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));

builder.Services.AddSingleton<ICompileTriggerChannel, CompileTriggerChannel>();
builder.Services.AddSingleton<ISendTriggerChannel, SendTriggerChannel>();

builder.Services.AddSingleton<ISapServiceLayerClient, SapServiceLayerClient>();
builder.Services.AddSingleton<ISoaPdfRenderer, RdlSoaPdfRenderer>();
builder.Services.AddSingleton<IEmailSender, MailKitEmailSender>();

builder.Services.AddSingleton<ISoaPartnerCompiler, SoaPartnerCompiler>();
builder.Services.AddSingleton<ISoaRetryService, SoaRetryService>();
builder.Services.AddSingleton<ICompileTask, CompileTask>();
builder.Services.AddSingleton<IRenderTask, RenderTask>();
builder.Services.AddSingleton<ISenderTask, SenderTask>();
builder.Services.AddSingleton<ICleanupTask, CleanupTask>();

builder.Services.AddHostedService<CompileWorker>();
builder.Services.AddHostedService<RenderWorker>();
builder.Services.AddHostedService<SenderWorker>();
builder.Services.AddHostedService<CleanupWorker>();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

if (app.Configuration.GetValue("AutoMigrate", true))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.Migrate();
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.MapTriggerEndpoints();

app.Run();

public partial class Program;
