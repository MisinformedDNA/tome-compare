using AngleSharp.Html.Parser;

internal static class TestParser
{
	public static void TestSingleCard()
	{
		var html = @"
<div class=""MuiPaper-root MuiPaper-elevation MuiPaper-rounded MuiPaper-elevation1 MuiCard-root css-1kj1ch"">
	<div class=""MuiCardContent-root css-168zwju"">
		<div class=""MuiStack-root css-1x9yu0b"">
			<p class=""MuiTypography-root MuiTypography-body1 css-fyswvn"">Account LV</p>
		</div>
		<div class=""MuiStack-root css-1mhitv4"">
			<div class=""MuiStack-root css-8v90jo"">
				<p class=""MuiTypography-root MuiTypography-body1 css-fyswvn"">10,889</p>
			</div>
			<p class=""MuiTypography-root MuiTypography-body1 css-vcvo44"">1,537 PTS</p>
		</div>
	</div>
</div>";

		var parser = new TomeParser();
		var cards = parser.ParseCards(html);

		Console.WriteLine($"Cards parsed: {cards.Count}");
		if (cards.Count > 0)
		{
			var card = cards[0];
			Console.WriteLine($"Card Name: '{card.Name}'");
			Console.WriteLine($"Card Points: '{card.Points}'");
			Console.WriteLine();
			
			// Verify expected values
			var expectedName = "Account LV";
			var expectedPoints = "1537"; // normalized without comma
			
			if (card.Name == expectedName && card.Points == expectedPoints)
			{
				Console.WriteLine("✓ Test PASSED: Parsing matches expected values");
			}
			else
			{
				Console.WriteLine("✗ Test FAILED:");
				if (card.Name != expectedName)
					Console.WriteLine($"  Expected name: '{expectedName}', got: '{card.Name}'");
				if (card.Points != expectedPoints)
					Console.WriteLine($"  Expected points: '{expectedPoints}', got: '{card.Points}'");
			}
		}
		else
		{
			Console.WriteLine("✗ Test FAILED: No cards parsed");
		}
	}
}
