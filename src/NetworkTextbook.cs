using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OfflineAnswer;

internal sealed partial class NetworkTextbook
{
	internal sealed record Entry(int Page, string Title, string Text, bool Reviewed);

	private readonly Entry[] entries = Array.Empty<Entry>();

	private readonly Dictionary<string, int[]> postings = new Dictionary<string, int[]>(StringComparer.Ordinal);

	internal NetworkTextbook(string root)
	{
		string path = Path.Combine(root, "knowledge", "network-textbook.json");
		try
		{
			using FileStream utf8Json = File.OpenRead(path);
			using JsonDocument jsonDocument = JsonDocument.Parse(utf8Json);
			entries = (from row in jsonDocument.RootElement.GetProperty("entries").EnumerateArray()
				select new Entry(row[0].GetInt32(), row[1].GetString() ?? string.Empty, row[2].GetString() ?? string.Empty, row[3].GetBoolean())).ToArray();
			foreach (JsonProperty item in jsonDocument.RootElement.GetProperty("postings").EnumerateObject())
			{
				postings.Add(item.Name, item.Value.EnumerateArray().Select(posting => posting.GetInt32()).ToArray());
			}
		}
		catch (Exception ex) when (((ex is IOException || ex is UnauthorizedAccessException || ex is JsonException || ex is InvalidOperationException || ex is KeyNotFoundException) ? 1 : 0) != 0)
		{
			entries = Array.Empty<Entry>();
			postings.Clear();
			AppLog.Event("textbook_unavailable");
		}
	}

	internal static bool IsNetworkQuestion(string question)
	{
		return NetworkTerms().IsMatch(question.Normalize(NormalizationForm.FormKC));
	}

	internal Entry[] Find(string question, int limit)
	{
		Dictionary<int, double> dictionary = new Dictionary<int, double>();
		foreach (string item in Terms(question).Distinct<string>(StringComparer.Ordinal))
		{
			if (postings.TryGetValue(item, out int[]? value) && value.Length * 6 <= entries.Length)
			{
				double num = Math.Log(1.0 + (double)entries.Length / (double)(value.Length + 1));
				int[] array = value;
				foreach (int key in array)
				{
					dictionary[key] = dictionary.GetValueOrDefault(key) + num;
				}
			}
		}
		var givens = Assignments(question);
		List<Entry> list = new List<Entry>(limit);
		foreach (KeyValuePair<int, double> item2 in from pair in dictionary
			where pair.Value >= 8.0
			orderby pair.Value * (entries[pair.Key].Reviewed ? 1.27 : 1.0) descending
			select pair)
		{
			Entry entry = entries[item2.Key];
			if (MissingOperand().IsMatch(entry.Text)) continue;
			// A worked example may include intermediate values. Reject it only
			// when it substitutes another value for a given of the same variable.
			if (givens.Count != 0)
			{
				var example = Assignments(entry.Text);
				if (givens.Any(g => example.Contains(g.Key) &&
					g.Except(example[g.Key]).Any() && example[g.Key].Except(g).Any())) continue;
			}
			if (!list.Any((Entry existing) => existing.Page == entry.Page))
			{
				list.Add(entry);
				if (list.Count == limit)
				{
					break;
				}
			}
		}
		return list.ToArray();
	}

	// Text extraction sometimes loses an entire side of a comparison. Reject
	// before page deduplication so a complete passage on the same page can win.
	[GeneratedRegex(@"[<>=≤≥≠]\s*(?:时[，,。]|[，,。；;]|$)", RegexOptions.CultureInvariant)]
	private static partial Regex MissingOperand();

	[GeneratedRegex(@"(?<![A-Za-z0-9_])([A-Za-z][A-Za-z0-9_]*)\s*[=＝]\s*([+-]?[0-9]+(?:\.[0-9]+)?)(?![0-9.])")]
	private static partial Regex Assignment();

	private static ILookup<string, string> Assignments(string text) =>
		Assignment().Matches(text).ToLookup(m => m.Groups[1].Value, m => m.Groups[2].Value, StringComparer.OrdinalIgnoreCase);

	internal static IEnumerable<string> Terms(string text)
	{
		foreach (Match item in IndexTerms().Matches(text.Normalize(NormalizationForm.FormKC).ToLowerInvariant()))
		{
			string term = item.Value;
			char c = term[0];
			if (c >= '㐀' && c <= '鿿')
			{
				for (int offset = 0; offset + 1 < term.Length; offset++)
				{
					yield return term.Substring(offset, 2);
				}
			}
			else if (term.Length >= 2 && term.Any(char.IsAsciiLetter))
			{
				yield return term;
			}
		}
	}

	[GeneratedRegex("[\\u3400-\\u9fff]+|[a-z0-9]+", RegexOptions.NonBacktracking)]

	private static partial Regex IndexTerms();

	[GeneratedRegex("计算机网络|互联网|因特网|局域网|广域网|以太网|无线网络|移动网络|数据链路|(?:物理|网络|应用|运输|传输)层|五层协议|七层模型|通信协议|网络协议|协议栈\n|分组交换|电路交换|报文交换|发送时延|传播时延|时延带宽积|信噪比|香农|奈奎斯特|奈氏|信道容量|码元|信道复用|时分复用|频分复用|码分复用\n|数据报|报文段|帧长|争用期|碰撞检测|碰撞域|广播域|网络拓扑|路由|转发表|交换机|集线器|下一跳|网关|子网|掩码|网络地址|广播地址|前缀匹配|片偏移|网际\n|域名|端口号|三次握手|四次挥手|慢开始|拥塞(?:控制|避免|窗口)|流量控制|滑动窗口|(?:超时|快速)重传|往返时间|确认号|停止等待|隐藏站|隐藏终端\n|网络安全|数字签名|数字证书|报文鉴别|防火墙|公钥|对称(?:密钥|加密)|时延抖动|蜂窝|无线局域网|网络管理|令牌桶|漏桶\n|(?<![A-Za-z0-9])(?:tcp|udp|ipv[46]|ip(?:sec)?|icmpv?6?|arp|rarp|cidr|ospf|rip|bgp|igmp|nat|vpn|mpls|sdn|ppp|crc|csma|vlan|dns|dhcp|https?|quic|ftp|tftp|smtp|pop3|imap|telnet|snmp|mime|rtt|ttl|mss|rwnd|cwnd|msl|sack|time_wait|rtsp|rtcp|rtp|rsvp|diffserv|wlan|wifi|wpan|lte|osi|adsl|hfc|ftth|fttx|traceroute|tracert|mac[ ]*地址|802\\.11)(?![A-Za-z0-9])\n|\\b\\d{1,3}(?:\\.\\d{1,3}){3}/\\d{1,2}\\b", RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]

	private static partial Regex NetworkTerms();
}
