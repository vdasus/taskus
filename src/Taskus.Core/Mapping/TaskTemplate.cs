using System.Text.RegularExpressions;
using Scriban;
using Scriban.Parsing;
using Scriban.Runtime;
using Scriban.Syntax;

namespace Taskus.Mapping;

/// <summary>A Scriban template from a task file.</summary>
/// <remarks>
/// A value that is a single <c>{{ expression }}</c> keeps the expression's type (number, date, null),
/// so a database sink gets typed values. Any other value renders to text.
/// </remarks>
public sealed partial class TaskTemplate
{
    private const int MAX_TEXT_LENGTH = 10_000_000;

    private readonly Template template;
    private readonly bool isExpression;

    private TaskTemplate(Template template, bool isExpression)
    {
        this.template = template;
        this.isExpression = isExpression;
    }

    [GeneratedRegex(@"^\s*\{\{(?<e>(?:(?!\{\{|\}\}).)*)\}\}\s*$", RegexOptions.Singleline)]
    private static partial Regex SingleExpression();

    /// <summary>The error, if any, lists Scriban's messages; the caller adds where the template is.</summary>
    public static Result<TaskTemplate> Parse(string text)
    {
        var expression = SingleExpression().Match(text);
        var template = expression.Success
            ? Template.Parse(expression.Groups["e"].Value, lexerOptions: new LexerOptions { Mode = ScriptMode.ScriptOnly })
            : Template.Parse(text);

        return template.HasErrors
            ? Result.Failure<TaskTemplate>(string.Join("; ", template.Messages))
            : new TaskTemplate(template, expression.Success);
    }

    /// <summary>Evaluates with the given top-level variables, e.g. <c>row</c>.</summary>
    /// <param name="missing">Receives the names of <c>row</c> fields the template reads but the row does not have; they read as null.</param>
    public Result<object?> Evaluate(string where, IReadOnlyDictionary<string, object?> variables, ISet<string>? missing = null)
    {
        var globals = new ScriptObject();
        foreach (var (name, value) in variables)
            globals[name] = value is Row row ? ToScript(row) : value;

        var context = new Context { MemberRenamer = member => member.Name, LimitToString = MAX_TEXT_LENGTH };
        if (missing is not null)
        {
            context.TryGetMember = (TemplateContext _, SourceSpan _, object target, string member, out object? value) =>
            {
                if (ReferenceEquals(target, globals["row"]))
                    missing.Add(member);
                value = null;
                return false;
            };
        }

        context.PushGlobal(globals);
        try
        {
            if (isExpression)
                return template.Evaluate(context);
            var text = template.Render(context);
            // Scriban cuts longer text and adds "..." without an error.
            return text.Length > MAX_TEXT_LENGTH
                ? Result.Failure<object?>($"{where}: the text is longer than {MAX_TEXT_LENGTH} characters")
                : text;
        }
        catch (ScriptRuntimeException ex)
        {
            return Result.Failure<object?>($"{where}: {ex.OriginalMessage}");
        }
    }

    /// <summary>A row as Scriban reads it. Read-only, so one copy can serve every template of a row.</summary>
    public static ScriptObject ToScript(Row row)
    {
        var result = new ScriptObject();
        foreach (var (key, value) in row)
            result[key] = value;
        result.IsReadOnly = true;
        return result;
    }

    // Npgsql gives DateOnly for a date column; the date functions of Scriban take only DateTime.
    private sealed class Context : TemplateContext
    {
        public override object? ToObject(SourceSpan span, object? value, Type destinationType) =>
            base.ToObject(span, value is DateOnly date && (destinationType == typeof(DateTime) || destinationType == typeof(DateTime?)) ? date.ToDateTime(default) : value, destinationType);
    }
}
