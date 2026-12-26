using OfflineAnswer;

internal static class PresentationTests
{
	internal static async Task Run()
	{
		const string raw = "## 一、这次重构改变了什么\n\n**1. 核心逻辑转变**\n*   **移除硬编码**：由模型判断。\n*   **直接理解图片**：保留原图。\n\n**总结：** 使用 `printf()`。";
		const string clean = "一、这次重构改变了什么\n\n1. 核心逻辑转变\n移除硬编码：由模型判断。\n直接理解图片：保留原图。\n\n总结： 使用 printf()。";
		var formatted = AnswerPresentation.Create(raw, "");
		if (formatted.Plain != clean || formatted.Blocks[0].Heading != 2 ||
			formatted.Blocks.Count(b => b.Bullet) != 2 ||
			!formatted.Blocks.Any(b => b.Runs?.Any(r => r.Style.HasFlag(AnswerStyle.Bold)) == true))
			throw new Exception("Invalid presentation: " + formatted.Plain);

		foreach (var literal in new[] { "- 5", "> 3", "- red\n- blue", "#include <stdio.h>\nint *p = &a;",
			"2 ** 10", "a * b", "a*b*c", "x > 3", "x = 2 * 3", "def foo(x):\n    # **keep**\n    return x**2",
			"{\"price\": \"**a**\"}", "```c\nint x = 1;", "$a*b*c$", "    return a * b" })
			Check(literal, literal);
		Check("**正确答案**", "正确答案");
		Check(@"\*   \*\*移除硬编码\*\*：由模型判断。", "移除硬编码：由模型判断。");
		Check("**原文**", "原文", "不要用 Markdown");
		Check("**结果**：x = 2 ** 10", "结果：x = 2 ** 10");
		Check("```py\nprint(r'\\*\\*中文\\*\\*')\n```", "print(r'\\*\\*中文\\*\\*')");
		Check("### 算法思想", "算法思想");
		Check("**时间复杂度：** O(n)", "时间复杂度： O(n)");
		Check("```python\n# **keep**\nprint(2 ** 10)\n```", "# **keep**\nprint(2 ** 10)");
		Check("**示例**\n```py\n    x = 1\n```\n**结束**", "示例\n    x = 1\n结束");
		Check("**原文**", "**原文**", "请原样输出");
		using var f = new Fixture { Input = new(new Question("测试"), 1, 1), Response = raw };
		var workflow = new AnswerWorkflow(f, f, f, () => 1);
		await workflow.RunAsync(HotkeyBinding.Parse("Ctrl+L")!, _ => {}, default);
		if (f.Delivered != clean || workflow.View.CopyAnswer != clean || workflow.View.Text != raw)
			throw new Exception("Raw and clean answers confused");
		f.Response = "second";
		await workflow.RunAsync(HotkeyBinding.Parse("Ctrl+L")!, _ => {}, default);
		workflow.NavigateHistory(-1);
		if (workflow.View.Text != raw || workflow.View.CopyAnswer != clean) throw new Exception("History lost original");
	}

	private static void Check(string input, string expected, string question = "")
	{
		string actual = AnswerPresentation.Create(input, question).Plain;
		if (actual != expected) throw new Exception($"Expected [{expected}], got [{actual}]");
	}
}
