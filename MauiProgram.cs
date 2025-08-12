using CommunityToolkit.Maui;
using Jindal;
using Jindal.Services;
using Jindal.Services.Interfaces;
using Jindal.Views;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using System.Reflection;
using Polly;
using Polly.Extensions.Http;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();

        // Configure the app
        builder
            .UseMauiApp<App>()
            .UseMauiCommunityToolkit()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-SemiBold.ttf", "OpenSansSemiBold");
            });

        // Add configuration
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream("Jindal.appsettings.json");
        if (stream != null)
        {
            var config = new ConfigurationBuilder()
                .AddJsonStream(stream)
                .Build();
            builder.Configuration.AddConfiguration(config);
        }

        // Register offline-first services with proper lifetime management
        RegisterOfflineFirstServices(builder.Services, builder.Configuration);
        
        // Configure logging with enhanced settings
        ConfigureLogging(builder.Logging);
        
        var app = builder.Build();
        
        // Initialize platform-specific components
        InitializePlatformSpecific();
        
        return app;
    }

    private static void RegisterOfflineFirstServices(IServiceCollection services, IConfiguration configuration)
    {
        // Core Services
        services.AddSingleton<ValidationHelper>();
        services.AddSingleton<ErrorHandlingService>();

        // Connectivity Service - must be registered first for dependency chain
        services.AddSingleton<ConnectivityService>();

        // Data Stores - Local SQLite Store (offline-first)
        services.AddSingleton<Jindal.Services.Interfaces.ILocalDataStore, LocalSqliteDataStore>();

        // HTTP Client for API with Polly retry policies
        services.AddHttpClient<ApiDataStore>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("User-Agent", "JindalGuestManagement/2.0.0");
        })
        .AddPolicyHandler(Polly.Extensions.Http.HttpPolicyExtensions
            .HandleTransientHttpError()
            .WaitAndRetryAsync(
                retryCount: 3,
                sleepDurationProvider: retryAttempt => TimeSpan.FromSeconds(Math.Pow(2, retryAttempt)),
                onRetry: (outcome, timespan, retryCount, context) =>
                {
                    System.Diagnostics.Debug.WriteLine($"HTTP Retry {retryCount} after {timespan}ms");
                }));

        // API Data Store (online)
        services.AddSingleton<Jindal.Services.Interfaces.IApiDataStore, ApiDataStore>();

        // Hybrid Data Service - main data interface for the app
        services.AddSingleton<HybridDataService>();

        // Background Sync Manager
        services.AddSingleton<Jindal.Services.Interfaces.ISyncManager, BackgroundSyncManager>();

        // Legacy DatabaseService for backward compatibility (initialize but don't inject)
        DatabaseService.InitializeServices(configuration);

        // Register all Views for dependency injection
        RegisterViews(services);
    }

    private static void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        // Core Services (only register non-static services)
        services.AddSingleton<ValidationHelper>();
        services.AddSingleton<ErrorHandlingService>();
        
        // Initialize the existing DatabaseService with hybrid support
        // This is done at startup to provide configuration and logging
        // Note: Logger will be set up properly when the app starts
        DatabaseService.InitializeServices(configuration);
        
        // Network Services with basic configuration
        services.AddHttpClient<ApiService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("User-Agent", "JindalGuestManagement/2.0.0");
        });

        services.AddSingleton<ConnectivityService>();
        
        // Register all Views for dependency injection
        RegisterViews(services);
    }

    private static void RegisterViews(IServiceCollection services)
    {
        // Register all views as transient
        services.AddTransient<MainPage>();
        services.AddTransient<DashboardPage>();
        services.AddTransient<LocationPage>();
        services.AddTransient<RoomPage>();
        services.AddTransient<CheckInOutPage>();
        services.AddTransient<ReportPage>();
        services.AddTransient<UserManagementPage>();
        services.AddTransient<SettingsPage>();
        services.AddTransient<LogoutPage>();
        services.AddTransient<Jindal.Views.LoadingPage>();
        services.AddTransient<ErrorPage>();
        
        // Modal/Detail pages
        services.AddTransient<AddCheckInOutPage>();
        services.AddTransient<AddEditLocationPage>();
        services.AddTransient<AddEditRoomPage>();
        services.AddTransient<AddEditUserPage>();
        services.AddTransient<AddGuestToSameRoomPage>();
        services.AddTransient<EditGuestPage>();
        services.AddTransient<CheckOutPage>();
    }

    private static void ConfigureLogging(ILoggingBuilder logging)
    {
        logging.AddDebug();
        
#if DEBUG
        logging.SetMinimumLevel(LogLevel.Debug);
#else
        logging.SetMinimumLevel(LogLevel.Information);
#endif
        
        // Configure specific loggers
        logging.AddFilter("Microsoft", LogLevel.Warning);
        logging.AddFilter("System", LogLevel.Warning);
        logging.AddFilter("Jindal", LogLevel.Debug);
    }

    private static void InitializePlatformSpecific()
    {
        // Initialize SQLite on Android
#if ANDROID
        SQLitePCL.Batteries_V2.Init();
        System.Diagnostics.Debug.WriteLine("SQLite initialized for Android");
#endif

        // Platform-specific initialization
#if WINDOWS
        System.Diagnostics.Debug.WriteLine("Windows platform initialized");
#endif

#if IOS
        System.Diagnostics.Debug.WriteLine("iOS platform initialized");
#endif

#if MACCATALYST
        System.Diagnostics.Debug.WriteLine("MacCatalyst platform initialized");
#endif
    }
}
