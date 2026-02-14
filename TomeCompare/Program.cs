using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using OfficeOpenXml;
using Microsoft.Playwright;

internal record Card(string Name, string Points);
internal record Row(string Name, List<string> Points);

internal static class Program
{
	internal const string BaseUrl = "https://idleontoolbox.com/account/world-4/tome?profile=";
	internal static readonly Regex PointsRegex = new(@"([0-9.,]+)\s*(?:PTS|Points)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

	private static async Task<int> Main(string[] args)
	{
		// Debug test mode
		if (args.Length == 1 && args[0] == "--test")
		{
			TestParser.TestSingleCard();
			return 0;
		}

		if (args.Length < 1)
		{
			Console.Error.WriteLine("Usage: TomeCompare <profile1> [profile2] [...]");
			return 1;
		}

		var profiles = args.ToList();
		ExcelPackage.LicenseContext = LicenseContext.NonCommercial;

		try
		{
			using var playwright = await Playwright.CreateAsync();
			await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });

			var fetcher = new TomeFetcher(browser);
			var parser = new TomeParser();

			var profileCards = new List<(string Profile, List<Card> Cards)>();
			foreach (var profile in profiles)
			{
				var html = await fetcher.FetchProfileHtmlAsync(profile);
				var cards = parser.ParseCards(html);
				if (cards.Count == 0)
				{
					throw new InvalidOperationException($"No tome cards parsed for profile '{profile}'.");
				}

				profileCards.Add((profile, cards));
			}

			var baselineNames = profileCards.First().Cards.Select(c => c.Name).ToList();
			var rows = BuildComparisonRows(baselineNames, profileCards);

			var outputFile = BuildOutputFileName(profiles);
			ExcelExporter.Write(outputFile, profiles, rows);

			Console.WriteLine($"Created {outputFile}");
			return 0;
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine($"Error: {ex.Message}");
			return 1;
		}
	}

	private static List<Row> BuildComparisonRows(List<string> baselineNames, List<(string Profile, List<Card> Cards)> profileCards)
	{
		var rows = new List<Row>();
		foreach (var name in baselineNames)
		{
			var values = new List<string>();
			foreach (var entry in profileCards)
			{
				var match = entry.Cards.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
				values.Add(match?.Points ?? "N/A");
			}
			rows.Add(new Row(name, values));
		}

		return rows;
	}

	private static string BuildOutputFileName(List<string> profiles)
	{
		var safeProfiles = profiles.Select(SanitizeSegment);
		var joined = string.Join('-', safeProfiles);
		return $"TomeCompare-{joined}.xlsx";
	}

	private static string SanitizeSegment(string input)
	{
		var invalidChars = Path.GetInvalidFileNameChars();
		var cleaned = new string(input.Select(ch => invalidChars.Contains(ch) ? '-' : ch).ToArray());
		return cleaned.Replace(' ', '-');
	}
}

internal sealed class TomeFetcher
{
	private readonly IBrowser _browser;

	public TomeFetcher(IBrowser browser)
	{
		_browser = browser;
	}

	public async Task<string> FetchProfileHtmlAsync(string profile)
	{
		var url = Program.BaseUrl + Uri.EscapeDataString(profile);
		await using var context = await _browser.NewContextAsync();
		var page = await context.NewPageAsync();

		try
		{
			var response = await page.GotoAsync(url, new PageGotoOptions
			{
				WaitUntil = WaitUntilState.NetworkIdle,
				Timeout = 30000
			});
			if (response == null || !response.Ok)
			{
				throw new InvalidOperationException($"Failed to load '{url}' (status {(int?)response?.Status}).");
			}

			// Check if we got redirected away from the tome page
			var finalUrl = page.Url;
			if (!finalUrl.Contains("/tome"))
			{
				throw new InvalidOperationException($"Page redirected from tome page to '{finalUrl}'. This usually means:\n" +
					"  1. The profile doesn't exist or isn't public\n" +
					"  2. The website requires authentication/login\n" +
					"  3. The URL structure has changed\n" +
					"Please check the profile name and try visiting the URL in a browser.");
			}

			// Wait for the React app to render the cards
			try
			{
				await page.WaitForSelectorAsync(".MuiCard-root", new PageWaitForSelectorOptions { State = WaitForSelectorState.Attached, Timeout = 30000 });
			}
			catch (TimeoutException)
			{
				// Save debug info
				var screenshotFile = $"debug-{profile}.png";
				await page.ScreenshotAsync(new PageScreenshotOptions { Path = screenshotFile, FullPage = true });
				var htmlFile = $"debug-{profile}.html";
				await File.WriteAllTextAsync(htmlFile, await page.ContentAsync());
				throw new InvalidOperationException($"Tome cards not found for profile '{profile}'. The profile may not exist, may be private, or may not have tome data. Debug files saved: {screenshotFile}, {htmlFile}");
			}
			
			return await page.ContentAsync();
		}
		catch (PlaywrightException ex)
		{
			throw new InvalidOperationException($"Error loading '{url}': {ex.Message}");
		}
	}
}

internal sealed class TomeParser
{
	public List<Card> ParseCards(string html)
	{
		var parser = new HtmlParser();
		var document = parser.ParseDocument(html);

		// Prefer explicit MUI card selection when available
		var cardNodes = document.QuerySelectorAll(".MuiCard-root");
		var cards = new List<Card>();

		if (cardNodes.Length > 0)
		{
			foreach (var cardNode in cardNodes)
			{
				var content = cardNode.QuerySelector(".MuiCardContent-root") ?? cardNode;
				var paragraphs = content.QuerySelectorAll("p");
				string? name = null;
				string? ptsText = null;

				foreach (var p in paragraphs)
				{
					var text = p.TextContent?.Trim();
					if (string.IsNullOrWhiteSpace(text)) continue;
					if (text.Contains("PTS", StringComparison.OrdinalIgnoreCase))
					{
						ptsText = text;
						continue;
					}
					if (name == null && !IsMostlyNumeric(text))
					{
						name = text;
					}
				}

				if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(ptsText))
				{
					var pts = ExtractPointsFromText(ptsText);
					name = NormalizeWhitespace(name);
					pts = NormalizeNumber(pts);
					if (!cards.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
					{
						cards.Add(new Card(name, pts));
					}
				}
			}
		}
		else
		{
			// Fallback heuristic if classes differ
			var containers = new HashSet<IElement>();
			foreach (var element in document.All)
			{
				if (!element.TextContent.Contains("Points", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}

				var container = FindContainer(element);
				if (container != null)
				{
					containers.Add(container);
				}
			}

			foreach (var container in containers)
			{
				var name = ExtractName(container);
				var points = ExtractPoints(container);

				if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(points))
				{
					continue;
				}

				name = NormalizeWhitespace(name);
				points = NormalizeNumber(points);

				if (cards.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
				{
					continue;
				}

				cards.Add(new Card(name, points));
			}
		}

		return cards;
	}

	private static IElement? FindContainer(IElement element)
	{
		var current = element;
		for (var i = 0; i < 5 && current != null; i++)
		{
			if (HasCardishClass(current))
			{
				return current;
			}

			current = current.ParentElement;
		}

		return null;
	}

	private static bool HasCardishClass(IElement element)
	{
		var classValue = element.GetAttribute("class") ?? string.Empty;
		return classValue.Contains("card", StringComparison.OrdinalIgnoreCase) ||
			   classValue.Contains("tome", StringComparison.OrdinalIgnoreCase) ||
			   classValue.Contains("item", StringComparison.OrdinalIgnoreCase);
	}

	private static string ExtractName(IElement container)
	{
		var header = container.QuerySelector("h1, h2, h3, h4, h5, h6, strong, b");
		if (header != null)
		{
			var headerText = header.TextContent?.Trim();
			if (!string.IsNullOrWhiteSpace(headerText) && !headerText.Contains("Points", StringComparison.OrdinalIgnoreCase))
			{
				return headerText;
			}
		}

		var textLines = container.TextContent.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
		foreach (var line in textLines)
		{
			if (line.Contains("Points", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			if (line.Contains("Qty", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			if (line.Length > 0)
			{
				return line;
			}
		}

		return string.Empty;
	}

	private static string ExtractPoints(IElement container)
	{
		var text = container.TextContent;
		var pointsMatch = Program.PointsRegex.Match(text);
		return pointsMatch.Success ? pointsMatch.Groups[1].Value : string.Empty;
	}

	private static string ExtractPointsFromText(string text)
	{
		var pointsMatch = Program.PointsRegex.Match(text);
		return pointsMatch.Success ? pointsMatch.Groups[1].Value : string.Empty;
	}

	private static bool IsMostlyNumeric(string text)
	{
		return int.TryParse(text, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out _);
	}

	private static string NormalizeWhitespace(string input)
	{
		return string.Join(' ', input.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
	}

    private static string NormalizeNumber(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        // Try parsing as integer with thousands separators
        if (int.TryParse(input, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var intValue))
            return intValue.ToString(CultureInfo.InvariantCulture);

        // Fallback: digits only
        var digitsOnly = Regex.Replace(input, @"\D", "");
        return digitsOnly.Length > 0 ? digitsOnly : input.Trim();
    }
}

internal static class ExcelExporter
{
	public static void Write(string filePath, List<string> profiles, List<Row> rows)
	{
		using var package = new ExcelPackage();
		var sheet = package.Workbook.Worksheets.Add("Tomes");

		var headers = new List<string> { "Name" };
		headers.Add("My Pts");
		if (profiles.Count > 1)
		{
			headers.AddRange(profiles.Skip(1));
		}

		for (var col = 0; col < headers.Count; col++)
		{
			sheet.Cells[1, col + 1].Value = headers[col];
		}

		for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
		{
			var row = rows[rowIndex];
			sheet.Cells[rowIndex + 2, 1].Value = row.Name;

			for (var colIndex = 0; colIndex < row.Points.Count; colIndex++)
			{
				sheet.Cells[rowIndex + 2, colIndex + 2].Value = row.Points[colIndex];
			}
		}

		sheet.Cells[sheet.Dimension.Address].AutoFitColumns();

		var output = new FileInfo(filePath);
		package.SaveAs(output);
	}
}
