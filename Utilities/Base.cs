using System.Diagnostics;
using System.Text.RegularExpressions;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Services;
using Google.Apis.Sheets.v4;
using Google.Apis.Sheets.v4.Data;
using Microsoft.Playwright;
using NUnit.Framework;

namespace TCGPlayerPriceScrapper_PlaywrightVersion.Utilities
{
    public class Base
    {
        protected static IPlaywright playwright;
        protected static IBrowser browser;

        protected static readonly object _sheetLock = new object();
        private static readonly object _logLock = new object();

        public List<(int SortIndex, IList<object> RowData)> pendingRows = new List<(int, IList<object>)>();
        public List<IList<object>> sheetRows = new List<IList<object>>();

        public string timeStamp;
        Stopwatch stopwatch;

        protected const string SpreadsheetId = "1xK3muMQsNsTTOC3w64AvusEHG79r_6q5yo0c1zgmAdU";
        protected const string SheetRange = "SealedItemsPriceTracker!A4:K";
        protected const string CredentialsFilePath = "credentials.json";

        // Traverses up from bin/Debug/net9.0/ to find the root project folder containing .csproj
        protected static string ProjectRootDirectory
        {
            get
            {
                var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
                while (dir != null && !File.Exists(Path.Combine(dir.FullName, "TCGPlayerPriceScrapper_PlaywrightVersion.csproj")))
                {
                    dir = dir.Parent;
                }
                return dir?.FullName ?? AppDomain.CurrentDomain.BaseDirectory;
            }
        }

        protected static string LogDirectory => Path.Combine(ProjectRootDirectory, "Logs");
        protected static string LogFilePath => Path.Combine(LogDirectory, "execution.log");

        [OneTimeSetUp]
        public async Task OneTimeSetup()
        {
            stopwatch = new Stopwatch();
            stopwatch.Start();

            // Creates the Logs folder inside the root project directory if missing
            if (!Directory.Exists(LogDirectory))
            {
                Directory.CreateDirectory(LogDirectory);
            }

            // Overwrites log file for a fresh execution run
            lock (_logLock)
            {
                File.WriteAllText(LogFilePath, $"=== TCGPlayer Scraper Log Run Started: {DateTime.Now} ===\n\n");
            }

            ClearStaleSheetData();

            playwright = await Playwright.CreateAsync();
            bool runHeadless = true;

            browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = runHeadless,
                Args = runHeadless
                    ? new[] { "--headless=new", "--disable-blink-features=AutomationControlled" }
                    : new[] { "--disable-blink-features=AutomationControlled" }
            });
        }

        public static void WriteLog(string message)
        {
            lock (_logLock)
            {
                File.AppendAllText(LogFilePath, $"[{DateTime.Now:HH:mm:ss}] {message}\n");
            }
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDown()
        {
            if (browser != null) await browser.CloseAsync();
            playwright?.Dispose();

            var sortedRows = pendingRows.OrderBy(r => r.SortIndex).ToList();

            int rowIndex = 4;
            foreach (var item in sortedRows)
            {
                var d = item.RowData;
                bool isStaticPrice = string.Equals(d[9]?.ToString(), "No", StringComparison.OrdinalIgnoreCase);

                string totalMxnFormula = isStaticPrice
                    ? $"=ROUNDUP(I{rowIndex}*(1 - K{rowIndex}), 0)"        // No: Use Column I directly (already MXN), still apply discount
                    : $"=ROUNDUP(F{rowIndex}*$C$1*(1 - K{rowIndex}), 0)";  // Yes: Convert Column F (USD) * Exchange Rate, apply discount

                string minMxnFormula = isStaticPrice
                    ? $"=I{rowIndex}"            // No: Already in MXN — do NOT multiply by exchange rate
                    : $"=I{rowIndex}*$C$1";      // Yes: Convert USD min price to MXN

                sheetRows.Add(new List<object> {
                    d[0],               // A: Barcode
                    d[1],               // B: Item #
                    d[2],               // C: Nombre
                    d[3],               // D: Base USD
                    d[4],               // E: Shipping USD
                    d[5],               // F: Total USD ($0.00 for "No" rows)
                    totalMxnFormula,    // G: Total MXN Formula
                    d[6],               // H: URL
                    d[7],               // I: Min USD / Direct MXN value
                    minMxnFormula,      // J: Min MXN Formula (Fixed!)
                    d[8]                // K: Descuento
                });

                rowIndex++;
            }

            timeStamp = CreateTimeStamp();
            stopwatch.Stop();
            TimeSpan ts = stopwatch.Elapsed;

            WriteLog($"=== Execution Finished in {ts.Hours:00}:{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds} ===");

            sheetRows.Add(new List<object> { "999", "Execution Complete", "Created on " + timeStamp, "", "", "", ts.Hours + ":" + ts.Minutes + ":" + ts.Seconds, "", "", "", "" });

            PushDataToGoogleSheet();
        }

        public async Task<(IBrowserContext Context, IPage Page)> CreateIsolatedPageAsync()
        {
            var context = await browser.NewContextAsync(new BrowserNewContextOptions
            {
                UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36",
                ViewportSize = new ViewportSize { Width = 1920, Height = 1080 },
                ExtraHTTPHeaders = new Dictionary<string, string>
                {
                    { "sec-ch-ua", @"""Not_A Brand"";v=""8"", ""Chromium"";v=""120"", ""Google Chrome"";v=""120""" },
                    { "sec-ch-ua-mobile", "?0" },
                    { "sec-ch-ua-platform", @"""Windows""" }
                }
            });

            var page = await context.NewPageAsync();
            return (context, page);
        }

        public void AddPendingRow(int sortIndex, IList<object> rawRow)
        {
            lock (_sheetLock)
            {
                pendingRows.Add((sortIndex, rawRow));
            }
        }

        private void ClearStaleSheetData()
        {
            try
            {
                GoogleCredential credential;
#pragma warning disable CS0618
                using (var stream = new FileStream(CredentialsFilePath, FileMode.Open, FileAccess.Read))
                {
                    credential = GoogleCredential.FromStream(stream).CreateScoped(SheetsService.Scope.Spreadsheets);
                }
#pragma warning restore CS0618

                var service = new SheetsService(new BaseClientService.Initializer()
                {
                    HttpClientInitializer = credential,
                    ApplicationName = "TCGPlayer Price Scrapper"
                });

                string rangeToClear = "SealedItemsPriceTracker!A4:K2000";
                var clearRequest = service.Spreadsheets.Values.Clear(new ClearValuesRequest(), SpreadsheetId, rangeToClear);
                clearRequest.Execute();

                WriteLog("Stale rows wiped from Tracker (Columns A to K down to row 2000).");
            }
            catch (Exception ex)
            {
                WriteLog($"Warning: Failed to clear automated sheet columns: {ex.Message}");
            }
        }

        private void PushDataToGoogleSheet()
        {
            GoogleCredential credential;
#pragma warning disable CS0618
            using (var stream = new FileStream(CredentialsFilePath, FileMode.Open, FileAccess.Read))
            {
                credential = GoogleCredential.FromStream(stream).CreateScoped(SheetsService.Scope.Spreadsheets);
            }
#pragma warning restore CS0618

            var service = new SheetsService(new BaseClientService.Initializer()
            {
                HttpClientInitializer = credential,
                ApplicationName = "TCGPlayer Price Scrapper"
            });

            var valueRange = new ValueRange { Values = sheetRows };
            var updateRequest = service.Spreadsheets.Values.Update(valueRange, SpreadsheetId, SheetRange);
            updateRequest.ValueInputOption = SpreadsheetsResource.ValuesResource.UpdateRequest.ValueInputOptionEnum.USERENTERED;
            updateRequest.Execute();
            WriteLog("Successfully updated Google Sheet with scraped data.");
        }
        public static string CreateTimeStamp()
        {
            // Obtiene el tiempo UTC actual para consistencia en cualquier servidor (Local o GitHub Actions)
            DateTime utcNow = DateTime.UtcNow;

            // Busca la zona horaria del Pacífico (Soporta Windows "Pacific Standard Time" y Linux/macOS "America/Los_Angeles")
            TimeZoneInfo pacificZone;
            try
            {
                pacificZone = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
            }
            catch (TimeZoneNotFoundException)
            {
                pacificZone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
            }

            // Convierte UTC a hora del Pacífico (Maneja automáticamente el cambio de horario de verano/invierno)
            DateTime pacificTime = TimeZoneInfo.ConvertTimeFromUtc(utcNow, pacificZone);

            string myDate = pacificTime.ToString("yyyy_MMM_dd");
            string myTime = pacificTime.ToLongTimeString().Replace(":", ".");
            return myDate + " " + myTime + " PST";
        }

        public async Task<string> GetItemPrice(IPage currentPage)
        {
            try
            {
                ILocator itemPrice = currentPage.Locator("//*[@class='spotlight__price']");
                await itemPrice.WaitForAsync(new LocatorWaitForOptions { Timeout = 18000 });
                return await itemPrice.IsVisibleAsync() ? await itemPrice.InnerTextAsync() : "$0";
            }
            catch { return "$0"; }
        }

        public async Task<string> GetItemShippingPrice(IPage currentPage)
        {
            try
            {
                ILocator shippingPrice = currentPage.Locator("//*[@class='spotlight__shipping']");
                await shippingPrice.WaitForAsync(new LocatorWaitForOptions { Timeout = 10000 });
                if (await shippingPrice.IsVisibleAsync())
                {
                    string shipText = await shippingPrice.InnerTextAsync();
                    if (shipText.Trim().Equals("Shipping: Included")) return "0";
                    Match match = Regex.Match(shipText, @"\$([0-9]+\.[0-9]{2})");
                    return match.Groups[1].Value;
                }
            }
            catch { }
            return "0";
        }

        public async Task<string> GetOtherListings(IPage currentPage)
        {
            try
            {
                ILocator listingsAvailable = currentPage.Locator("[class^='view-all-listings__other-listings']");
                await listingsAvailable.WaitForAsync(new LocatorWaitForOptions { Timeout = 10000 });
                return await listingsAvailable.IsVisibleAsync() ? await listingsAvailable.InnerTextAsync() : "No other listings";
            }
            catch { return "No other listings"; }
        }

        public async Task<string> GetItemMarketPrice(IPage currentPage)
        {
            try
            {
                ILocator currentMarketPrice = currentPage.Locator("//tr[td[text()='Market Price']]/td[2]");
                await currentMarketPrice.WaitForAsync(new LocatorWaitForOptions { Timeout = 10000 });
                return await currentMarketPrice.IsVisibleAsync() ? await currentMarketPrice.InnerTextAsync() : "0";
            }
            catch { return "0"; }
        }
    }
}