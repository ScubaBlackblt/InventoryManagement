
using Microsoft.Extensions.Logging;
using InventoryManagment.Data;

namespace MauiHybridApp1;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();

        builder
            .UseMauiApp<App>()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
            });

        builder.Services.AddMauiBlazorWebView();

        // Register the SQLite database
        string databasePath = Path.Combine(
            FileSystem.AppDataDirectory,
            "Invitory.db"
        );

        builder.Services.AddSingleton<InventoryDatabase>(
            new InventoryDatabase(databasePath)
        );

#if DEBUG
        builder.Services.AddBlazorWebViewDeveloperTools();
        builder.Logging.AddDebug();
#endif

        return builder.Build();
    }
}
