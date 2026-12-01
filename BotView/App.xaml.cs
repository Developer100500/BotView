using System.Configuration;
using System.Data;
using System.Windows;
using System.Collections.Generic;
using System.Net.Http;
using BotView.Configuration;
using BotView.Services;
using BotView.Services.Integrations.Ccxt;
using BotView.Services.Integrations.Quik;
using BotView.Services.OrderBooks.Commands;

namespace BotView
{
    public partial class App : Application
    {
        // Сервисы приложения
        public static IDataProvider DataProvider { get; private set; } = null!;
        public static IExchangeService ExchangeService { get; private set; } = null!;
        public static IExchangeLogger ExchangeLogger { get; private set; } = null!;
        public static IDataProviderLogger DataProviderLogger { get; private set; } = null!;
        public static IMarketDataService MarketDataService { get; private set; } = null!;

        /// <summary>The provider initialized at startup for the futures quote widget.</summary>
        public static IQuoteProvider QuoteProvider { get; private set; } = null!;

        public static ICoinInfoProvider CoinInfoProvider { get; private set; } = null!;
        public static IOrderBookService OrderBookService { get; } = new OrderBookService();
        public static ITradingAccountStore TradingAccounts { get; } = new TradingAccountStore();
        public static ICredentialStore TradingCredentials { get; } = new WindowsCredentialStore();
        public static IAccountConnectionVerifier AccountVerifier { get; } = new AccountConnectionVerifier();
        public static TradingSessionManager TradingSessions { get; } = new(TradingAccounts, TradingCredentials);
        public static BookCommandSettingsStore BookCommands { get; } = new();
        public static BookCommandInputRouter? CommandInput { get; private set; }
        private static readonly HttpClient QuoteHttpClient = new() { Timeout = TimeSpan.FromSeconds(15) };
        private static readonly HttpClient CoinInfoHttpClient = new() { Timeout = TimeSpan.FromSeconds(20) };
        public static TimeSpan RealtimePollInterval { get; set; } = TimeSpan.FromSeconds(1);

        // Доступ к конфигурации бирж через статический класс
        public static List<string> AvailableExchanges => ExchangeConfig.AvailableExchanges;

        public static List<string> ActiveExchanges => ExchangeConfig.GetActiveExchanges();

        public static List<string> SupportedTimeframes => ExchangeConfig.SupportedTimeframes;

        public static List<string> DefaultSymbols => ExchangeConfig.DefaultSymbols;

        public static ApplicationDefaults Defaults => ExchangeConfig.Defaults;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // Инициализация сервисов при запуске приложения
            InitializeServices();
            CommandInput = new BookCommandInputRouter();
        }

        /// <summary>
        /// Инициализирует сервисы приложения с настройками по умолчанию
        /// </summary>
        private void InitializeServices()
        {
            try
            {
                // Создание логгеров
                DataProviderLogger = new ConsoleDataProviderLogger();
                ExchangeLogger = new ConsoleExchangeLogger();

                var dataProvider = new DataProvider();
                DataProvider = dataProvider;

                // Получение настроек из конфигурации
                var cacheSettings = ExchangeConfig.GetCacheSettings();
                var connectionSettings = ExchangeConfig.GetConnectionSettings();

                // Создание ExchangeService с настройками из конфигурации и логгером
                ExchangeService = new ExchangeService(
                    CcxtMarketDataProvider.CreateDefaults(RealtimePollInterval)
                        .Cast<IInstrumentProvider>().Append(new QuikInstrumentProvider()),
                    logger: ExchangeLogger,
                    cacheExpirationMinutes: cacheSettings.ExpirationMinutes,
                    maxRetryAttempts: connectionSettings.MaxRetryAttempts,
                    baseRetryDelaySeconds: connectionSettings.RetryDelaySeconds
                );
                dataProvider.SetExchangeService(ExchangeService);

                var candleStore = new CandleStore();
                MarketDataService = new MarketDataService(ExchangeService, candleStore);
                QuoteProvider = new YahooFinanceQuoteProvider(QuoteHttpClient);
                CoinInfoProvider = new CoinGeckoInfoProvider(CoinInfoHttpClient,
                    Environment.GetEnvironmentVariable("COINGECKO_DEMO_API_KEY"));

                // Логирование успешной инициализации
                System.Diagnostics.Debug.WriteLine("Services initialized successfully");
                System.Diagnostics.Debug.WriteLine($"Default exchange: {Defaults.Exchange}");
                System.Diagnostics.Debug.WriteLine($"Default symbol: {Defaults.Symbol}");
                System.Diagnostics.Debug.WriteLine($"Default timeframe: {Defaults.Timeframe}");
                System.Diagnostics.Debug.WriteLine($"Cache expiration: {cacheSettings.ExpirationMinutes} minutes");
                System.Diagnostics.Debug.WriteLine($"Max retry attempts: {connectionSettings.MaxRetryAttempts}");
            }
            catch (Exception ex)
            {
                // Логирование ошибки инициализации
                System.Diagnostics.Debug.WriteLine($"Failed to initialize services: {ex.Message}");
                System.Diagnostics.Debug.WriteLine($"Failed to initialize services: {ex.StackTrace}");

                throw ex;

                // В случае ошибки создаем базовые сервисы
                //DataProviderLogger = new ConsoleDataProviderLogger();
                //ExchangeLogger = new ConsoleExchangeLogger();
                //DataProvider = new DataProvider();
                //ExchangeService = new ExchangeService(ExchangeLogger);
            }
        }

        /// <summary>Stops account supervision and closes credential storage; saved keys and exchange orders remain.</summary>
        protected override void OnExit(ExitEventArgs e)
        {
            CommandInput?.Dispose();
            TradingSessions.DisposeAsync().AsTask().GetAwaiter().GetResult();
            TradingCredentials.Dispose();
            // Логирование завершения приложения
            System.Diagnostics.Debug.WriteLine("Application shutting down");

            if (MarketDataService != null)
            {
                MarketDataService.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            if (ExchangeService != null)
                ExchangeService.DisposeAsync().AsTask().GetAwaiter().GetResult();

            QuoteHttpClient.Dispose();
            CoinInfoHttpClient.Dispose();

            base.OnExit(e);
        }
    }
}
