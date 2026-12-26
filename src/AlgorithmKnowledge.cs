using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace OfflineAnswer;

internal sealed class AlgorithmKnowledge
{
	internal sealed record Card(string Id, string Title, string[] Keywords, string Notes);

	private const int MaxCards = 2;

	private const int MaxCardCharacters = 450;

	private readonly Card[] cards;

	internal AlgorithmKnowledge(string root)
	{
		string path = Path.Combine(root, "knowledge", "algorithms.json");
		try
		{
			JsonSerializerOptions options = new JsonSerializerOptions
			{
				PropertyNameCaseInsensitive = true
			};
			cards = (from card in (JsonSerializer.Deserialize<Card[]>(File.ReadAllText(path), options) ?? Array.Empty<Card>()).Where(delegate(Card card)
				{
					if ((object)card != null && !string.IsNullOrWhiteSpace(card.Id) && !string.IsNullOrWhiteSpace(card.Title) && card.Title.Length <= 60 && !string.IsNullOrWhiteSpace(card.Notes) && card.Notes.Length <= 450)
					{
						string[] keywords = card.Keywords;
						if (keywords != null)
						{
							return keywords.Length > 0;
						}
						return false;
					}
					return false;
				}).DistinctBy((Card card) => card.Id)
				select card with
				{
					Keywords = (from word in card.Keywords.Where((string word) => !string.IsNullOrWhiteSpace(word)).Select(Normalize)
						where word.Length >= 2
						select word).Distinct().ToArray()
				}).ToArray();
		}
		catch (Exception ex) when (((ex is IOException || ex is UnauthorizedAccessException || ex is JsonException) ? 1 : 0) != 0)
		{
			AppLog.Write("离线算法知识库无法读取，改用模型直接作答。");
			cards = Array.Empty<Card>();
		}
	}

	internal Card[] Find(string question)
	{
		string text = Normalize(question);
		(Card Card, int Score)[] ranked = (from card in cards
			select (Card: card, Score: Score(card, text)) into result
			where result.Score > 0
			orderby result.Score descending
			select result).ToArray();
		if (ranked.Length == 0)
		{
			return Array.Empty<Card>();
		}
		return (from result in ranked.Where(((Card Card, int Score) result) => result.Score * 2 >= ranked[0].Score).Take(2)
			select result.Card).ToArray();
	}

	private static int Score(Card card, string text)
	{
		string[] matches = card.Keywords.Where((string word) => text.Contains(word, StringComparison.Ordinal)).ToArray();
		return matches.Where((string word) => !matches.Any((string other) => other.Length > word.Length && other.Contains(word, StringComparison.Ordinal))).Sum((string word) => Math.Min(8, word.Length));
	}

	private static string Normalize(string text)
	{
		return string.Concat(from character in text.Normalize(NormalizationForm.FormKC).ToLowerInvariant()
			where !char.IsWhiteSpace(character)
			select character);
	}
}
