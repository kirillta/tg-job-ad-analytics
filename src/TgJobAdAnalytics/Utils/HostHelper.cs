using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TgJobAdAnalytics.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OpenAI.Chat;
using System.ClientModel;
using TgJobAdAnalytics.Models.Messages;
using TgJobAdAnalytics.Models.OpenAI;
using TgJobAdAnalytics.Models.Reports;
using TgJobAdAnalytics.Models.Reports.Metadata;
using TgJobAdAnalytics.Models.Salaries;
using TgJobAdAnalytics.Models.Stacks;
using TgJobAdAnalytics.Models.Uploads;
using TgJobAdAnalytics.Models.Uploads.Enums;
using TgJobAdAnalytics.Models.Vectors;
using TgJobAdAnalytics.Services;
using TgJobAdAnalytics.Services.Localization;
using TgJobAdAnalytics.Services.Locations;
using TgJobAdAnalytics.Services.Messages;
using TgJobAdAnalytics.Services.Pipelines;
using TgJobAdAnalytics.Services.Pipelines.Implementations;
using TgJobAdAnalytics.Services.Reports;
using TgJobAdAnalytics.Services.Reports.Html;
using TgJobAdAnalytics.Services.Reports.Metadata;
using TgJobAdAnalytics.Services.Salaries;
using TgJobAdAnalytics.Services.Stacks;
using TgJobAdAnalytics.Services.Uploads;
using TgJobAdAnalytics.Services.Vectors;
using TgJobAdAnalytics.Services.Analytics;
using TgJobAdAnalytics.Services.Positions;

namespace TgJobAdAnalytics.Utils;

public static class HostHelper
{
    public async static Task ApplyDatabaseMigrations(IServiceProvider services)
    { 
        var dbContext = services.GetRequiredService<ApplicationDbContext>();
        await dbContext.Database.MigrateAsync();
        await dbContext.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        await dbContext.Database.ExecuteSqlRawAsync("PRAGMA synchronous=NORMAL;");
    }


    public static IHost BuildHost(string[] args) =>
        Host.CreateDefaultBuilder(args)
        .ConfigureLogging(logging =>
        {
            logging.ClearProviders();
            logging.AddConsole(options =>
            {
                options.FormatterName = "simple";
            });
            logging.AddSimpleConsole(options =>
            {
                options.SingleLine = true;
                options.IncludeScopes = false;
                options.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
                options.UseUtcTimestamp = true;
            });
        })
        .ConfigureServices((context, services) =>
        {
            services.AddDbContextFactory<ApplicationDbContext>();
            services.Configure<UploadOptions>(options =>
            {
                options.BatchSize = int.Parse(context.Configuration["Upload:BatchSize"]!);
                options.MaxConcurrentFiles = context.Configuration.GetValue<int?>("Upload:MaxConcurrentFiles") ?? options.MaxConcurrentFiles;
                options.RetryJobAdClassification = context.Configuration.GetValue<bool>("Upload:RetryJobAdClassification");
                options.Mode = Enum.Parse<UploadMode>(context.Configuration["Upload:Mode"]!);
                options.SourcePath = GetOperationalPath("sources");
            });

            services.AddOptions<UploadOptions>()
                .Validate(options => options.MaxConcurrentFiles > 0, "Upload:MaxConcurrentFiles must be greater than zero.")
                .ValidateOnStart();

            services.AddOptions<OpenAiOptions>()
                .Bind(context.Configuration.GetSection("OpenAI"))
                .Validate(options => !string.IsNullOrWhiteSpace(options.Model), "OpenAI:Model is required.")
                .ValidateOnStart();

            services.Configure<ParallelOptions>(options =>
            {
                options.MaxDegreeOfParallelism = Environment.ProcessorCount;
            });

            services.Configure<VectorizationOptions>(context.Configuration.GetSection("Vectorization"));

            services.Configure<RateOptions>(options => 
            { 
                options.RateApiUrl = new Uri("https://www.cbr.ru/scripts/XML_dynamic.asp");
                options.RateSourcePath = GetOperationalPath("config", "rates", "rates.csv");
            });

            services.Configure<ReportPrinterOptions>(options =>
            {
                options.OutputPath = GetOperationalPath("output");
                options.TemplatePath = Path.Combine("Views", "Reports");
            });

            services.Configure<SiteMetadataOptions>(options => 
            {
                options.BaseUrl = context.Configuration["SiteMetadata:BaseUrl"]!;
                options.SiteName = context.Configuration["SiteMetadata:SiteName"]!;
                options.DefaultOgImagePath = context.Configuration["SiteMetadata:DefaultOgImagePath"] ?? string.Empty;
                options.Locales = [.. context.Configuration.GetSection("SiteMetadata:Locales").Get<string[]>()!];
                options.PrimaryLocale = context.Configuration["SiteMetadata:PrimaryLocale"]!;
                options.JsonLdType = Enum.Parse<JsonLdType>(context.Configuration["SiteMetadata:JsonLdType"]!);
                options.LocalizationPath = Path.Combine(context.Configuration["SiteMetadata:LocalizationPath"]!);
            });

            services.Configure<StackMappingOptions>(options =>
            {
                options.MappingFilePath = GetOperationalPath("config", "stacks", "channel-stacks.json");
            });

            services.Configure<StackFilteringConfiguration>(
                context.Configuration.GetSection("StackFiltering"));

            services.AddSingleton(serviceProvider =>
            { 
                var credentials = new ApiKeyCredential(Environment.GetEnvironmentVariable("PNKL_OPEN_AI_KEY")!);

                var options = new OpenAI.OpenAIClientOptions
                {
                    UserAgentApplicationId = "TgJobAdAnalytics",
                    RetryPolicy = new System.ClientModel.Primitives.ClientRetryPolicy(maxRetries: 3)
                };

                var openAiOptions = serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<OpenAiOptions>>().Value;
                return new ChatClient(openAiOptions.Model, credentials, options);
            });

            services.AddSingleton<ConsoleStatusLinePrinter>();

            services.AddSingleton<RateApiClient>();
            services.AddSingleton<RateSourceManager>();
            services.AddSingleton<RateServiceFactory>();

            services.AddTransient<TelegramChatPersistenceService>();
            services.AddTransient<TelegramMessagePersistenceService>();
            services.AddTransient<TelegramAdPersistenceService>();
            services.AddSingleton<JobAdClassificationService>();
            services.AddTransient<SimilarityCalculator>();
            services.AddTransient<TelegramChatImportService>();

            services.AddTransient<PositionLevelExtractionService>();
            services.AddSingleton<PositionLevelResolver>();

            services.AddTransient(serviceProvider => 
            {
                var dbContext = serviceProvider.GetRequiredService<ApplicationDbContext>();
                var rateServiceFactory = serviceProvider.GetRequiredService<RateServiceFactory>();

                return new SalaryProcessingServiceFactory(dbContext, rateServiceFactory);    
            });
        
            services.AddSingleton<SalaryExtractionService>();
            services.AddSingleton<SalaryPersistenceService>();
            services.AddTransient<SalaryExtractionProcessor>();
            services.AddTransient<SalaryLevelUpdateProcessor>();

            services.AddSingleton<LocationFormatExtractionService>();
            services.AddTransient<LocationFormatBackfillProcessor>();
            services.AddSingleton<IPipeline, LocationFormatBackfillPipeline>();
        
            services.AddSingleton<ChannelStackMappingManager>();
            services.AddScoped<ChannelStackResolverFactory>();
            services.AddTransient<StackBackfillService>();
        
            services.AddSingleton<IPipeline, SalaryLevelUpdatePipeline>();
            services.AddSingleton<IPipeline, DistinctAdsPipeline>();
            services.AddSingleton<IPipeline, InitVectorsPipeline>();
            services.AddSingleton<IPipeline, DeterministicIdMigrationPipeline>();
            services.AddSingleton<IPipeline, AssignDotnetStackToChatsPipeline>();
            services.AddSingleton<IPipelineRunner, PipelineRunner>();

            services.AddTransient<StackComparisonDataBuilder>();
            services.AddTransient<StackAwareStatisticsCalculator>();
            services.AddTransient<MetadataBuilder>();
            services.AddSingleton<ILocalizationProvider, InMemoryLocalizationProvider>();
            services.AddSingleton<ReportGroupLocalizer>();
            services.AddSingleton<UiLocalizer>();
            services.AddTransient<ReportGenerationService>();
            services.AddTransient<IReportExporter, HtmlReportExporter>();

            services.AddSingleton<OptionVectorizationConfig>();
            services.AddSingleton<MinHashVectorizer>();
            services.AddScoped<VectorStore>();
            services.AddScoped<VectorIndex>();
            services.AddTransient<VectorsBackfillService>();

            services.AddTransient<ProcessOrchestrator>();
        })
        .Build();


    static string GetOperationalPath(params string[] relativePathSegments) 
        => Path.GetFullPath(Path.Combine([AppContext.BaseDirectory, "..", "..", "..", "..", "..", .. relativePathSegments]));
}
