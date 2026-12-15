using FluentValidation;
using FluentValidation.Results;
using FluentValidation.Validators;
using MimeKit;
using Taskus.Mapping;

namespace Taskus.Config;

/// <summary>Rules a bound task must satisfy before anything runs. Every failed rule is reported at once.</summary>
public static class TaskValidation
{
    private static readonly TaskValidator Validator = new();

    public static Result<TaskOptions> Validate(TaskOptions task)
    {
        var result = Validator.Validate(task);
        return result.IsValid ? task : Result.Failure<TaskOptions>(string.Join("; ", result.Errors.Select(Describe)));
    }

    // FluentValidation paths are .NET member names ("Sink.Url"); task files use camelCase ("sink.url").
    private static string Describe(ValidationFailure failure) =>
        failure.PropertyName.Length == 0
            ? failure.ErrorMessage
            : $"{string.Join('.', failure.PropertyName.Split('.').Select(s => char.ToLowerInvariant(s[0]) + s[1..]))}: {failure.ErrorMessage}";

    internal static void Template<T>(string? text, ValidationContext<T> context)
    {
        if (text is not null && TaskTemplate.Parse(text) is { IsFailure: true } parsed)
            context.AddFailure(parsed.Error);
    }

    // MimeKit accepts a bare local part ("admin"); a mail server needs the domain too.
    internal static bool AreAddresses(string? text) =>
        text is not null && InternetAddressList.TryParse(text.Replace(';', ','), out var list) && list.Count > 0
        && list.Mailboxes.All(m => m.Address.Contains('@'));

    private sealed class TaskValidator : AbstractValidator<TaskOptions>
    {
        public TaskValidator()
        {
            RuleFor(x => x.Source).SetAsyncValidator(new ConnectorValidator<SourceOptions>(
                Connectors.All.Where(c => c.Source is not null).Select(c => (c.Source!.OptionsType, c.Source.Validator))));
            RuleFor(x => x.Sink).SetAsyncValidator(new ConnectorValidator<SinkOptions>(
                Connectors.All.Where(c => c.Sink is not null).Select(c => (c.Sink!.OptionsType, c.Sink.Validator))));
            RuleFor(x => x.Map).Custom((map, context) =>
            {
                foreach (var (field, text) in map)
                {
                    if (field.Length == 0)
                        context.AddFailure("field names must not be empty");
                    else if (text is null)
                        context.AddFailure($"field '{field}': has no value; write '' for an empty text");
                    else if (TaskTemplate.Parse(text) is { IsFailure: true } parsed)
                        context.AddFailure($"field '{field}': {parsed.Error}");
                }
            });
            RuleFor(x => x.Name).Must(name => name!.IndexOfAny(Path.GetInvalidFileNameChars()) < 0).When(x => x.Name is not null)
                .WithMessage("must not contain characters that a file name cannot have; it names the report file");
            RuleFor(x => x.MaxErrors).GreaterThanOrEqualTo(0).WithMessage("must not be negative");
            RuleForEach(x => x.LogExclude).NotEmpty().WithMessage("field names must not be empty");
            RuleFor(x => x.Smtp).NotNull().When(x => x.Report.MailTo is not null).WithMessage("is required by report.mailTo");
            RuleFor(x => x.Smtp).NotNull().When(x => x.Sink is SmtpSinkOptions).WithMessage("is required by the smtp sink");
            RuleFor(x => x.Smtp!).SetValidator(new SmtpValidator()).When(x => x.Smtp is not null);
            // A file that stopped stays in the input folder; the next run would write its rows before the failed one again.
            RuleFor(x => ((ExcelSourceOptions)x.Source).Failed).NotNull()
                .When(x => x.Source is ExcelSourceOptions { Processed: not null, Failed: null } && KeepsWrittenRows(x.Sink))
                .OverridePropertyName("Source.Failed")
                .WithMessage("is required with processed when the sink keeps written rows (http, smtp, database with transaction perRow): " +
                    "a file that stopped would stay in the input folder and the next run would write its rows again");
            RuleFor(x => x.Report.MailTo).Must(AreAddresses).When(x => x.Report.MailTo is not null)
                .WithMessage("must be e-mail addresses separated by , or ;");
        }
    }

    // Excel files are saved only when the unit completes, and transaction all rolls back: those sinks keep nothing of a stopped unit.
    private static bool KeepsWrittenRows(SinkOptions sink) => sink is not (ExcelSinkOptions or IDbSinkOptions { Transaction: TransactionScope.All });

    // SetInheritanceValidator wants each options type at compile time; the connectors give it as a Type.
    private sealed class ConnectorValidator<TBase> : PolymorphicValidator<TaskOptions, TBase>
    {
        public ConnectorValidator(IEnumerable<(Type Options, IValidator Validator)> parts)
        {
            foreach (var (options, validator) in parts)
                Add(options, validator);
        }
    }

    private sealed class SmtpValidator : AbstractValidator<SmtpOptions>
    {
        public SmtpValidator()
        {
            RuleFor(x => x.Server).NotEmpty().WithMessage("must not be empty");
            RuleFor(x => x.Port).InclusiveBetween(1, 65535).WithMessage("must be 1 to 65535");
            RuleFor(x => x.From).Must(from => MailboxAddress.TryParse(from, out var mailbox) && mailbox.Address.Contains('@')).WithMessage("must be an e-mail address");
        }
    }

    internal sealed class ExcelSourceValidator : AbstractValidator<ExcelSourceOptions>
    {
        public ExcelSourceValidator()
        {
            RuleFor(x => x.Folder).NotEmpty().WithMessage("must not be empty");
            RuleFor(x => x.Pattern).NotEmpty().WithMessage("must not be empty");
        }
    }

    internal sealed class DbSourceValidator<T> : AbstractValidator<T> where T : IDbSourceOptions
    {
        public DbSourceValidator()
        {
            RuleFor(x => x.Connection).NotEmpty().WithMessage("must not be empty");
            RuleFor(x => x.Query).NotEmpty().WithMessage("must not be empty");
        }
    }

    internal sealed class ExcelSinkValidator : AbstractValidator<ExcelSinkOptions>
    {
        public ExcelSinkValidator()
        {
            RuleFor(x => x.Folder).NotEmpty().WithMessage("must not be empty");
            RuleFor(x => x.File).NotEmpty().WithMessage("must not be empty").Custom(Template);
            RuleFor(x => x.Sheet).NotEmpty().WithMessage("must not be empty");
        }
    }

    internal sealed class DbSinkValidator<T> : AbstractValidator<T> where T : IDbSinkOptions
    {
        public DbSinkValidator()
        {
            RuleFor(x => x.Connection).NotEmpty().WithMessage("must not be empty");
            RuleFor(x => x.Table).NotEmpty().WithMessage("must not be empty");
        }
    }

    internal abstract class HttpEndpointValidator<T> : AbstractValidator<T> where T : IHttpEndpointOptions
    {
        protected HttpEndpointValidator()
        {
            RuleFor(x => x.Method).IsInEnum().WithMessage("must be GET | POST | PUT | PATCH | DELETE");
            RuleFor(x => x.Url).NotEmpty().WithMessage("must not be empty").Custom(Template);
            RuleFor(x => x.Timeout).Must(t => t is > 0 and <= 3600).WithMessage("must be more than 0 and at most 3600 seconds");
            // The upper end keeps a mistyped value from stalling a run or overflowing a TimeSpan.
            RuleFor(x => x.RateLimit).Must(r => r == 0 || r is >= 0.001 and <= 1000)
                .WithMessage("must be 0 (no limit) or between 0.001 and 1000 requests per second");
            RuleFor(x => x.Headers.Keys).Must(keys => keys.All(k => k.Length > 0)).WithName("headers").WithMessage("names must not be empty");
            // Exponential backoff: 10 attempts from 300 s already wait days; more would stall a scheduled run for good.
            RuleFor(x => x.Retry!.Attempts).InclusiveBetween(0, 10).When(x => x.Retry is not null).WithMessage("must be 0 to 10");
            RuleFor(x => x.Retry!.Delay).InclusiveBetween(0, 300).When(x => x.Retry is not null).WithMessage("must be 0 to 300 seconds");
            RuleFor(x => x.Body).Custom(Template);
            RuleFor(x => x.Body)
                .Must((options, _) => options.Method is HttpMethodName.Post or HttpMethodName.Put or HttpMethodName.Patch)
                .When(x => x.Body is not null).WithMessage("needs method POST, PUT or PATCH");
        }
    }

    internal sealed class HttpSourceValidator : HttpEndpointValidator<HttpSourceOptions>;

    internal sealed class HttpSinkValidator : HttpEndpointValidator<HttpSinkOptions>;
}
