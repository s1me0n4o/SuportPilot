using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using SupportPilot.Gateway.Authentication;
using SupportPilot.Gateway.Refunds.Execution;

namespace SupportPilot.Gateway.Refunds;

/// <summary>
/// Rejects a threshold under an invalid tenant or a currency that is not three uppercase letters, an amount of zero or
/// less, and rate-limit and execution settings out of range. Messages name the configuration path.
/// </summary>
public sealed partial class RefundOptionsValidator : IValidateOptions<RefundOptions>
{
    private const string ThresholdsPath = $"{RefundOptions.SectionName}:{nameof(RefundOptions.SecondApprovalThresholds)}";
    private const string RateLimitPath = $"{RefundOptions.SectionName}:{nameof(RefundOptions.RateLimit)}";

    public ValidateOptionsResult Validate(string? name, RefundOptions options)
    {
        var failures = new List<string>();

        foreach (var (tenantId, thresholds) in options.SecondApprovalThresholds ?? [])
        {
            var tenantPath = $"{ThresholdsPath}:{tenantId}";
            if (!TenantId.IsValid(tenantId))
            {
                failures.Add($"{tenantPath}: the tenant must be a lowercase slug of 1-{TenantId.MaxLength} characters (a-z, 0-9, '-').");
            }

            foreach (var (currency, amount) in thresholds ?? [])
            {
                var currencyPath = $"{tenantPath}:{currency}";
                if (!CurrencyPattern().IsMatch(currency))
                {
                    failures.Add($"{currencyPath}: the currency must be three uppercase letters (ISO 4217, for example USD).");
                }

                if (amount <= 0)
                {
                    failures.Add($"{currencyPath}: the amount must be greater than zero.");
                }
            }
        }

        var rateLimit = options.RateLimit;
        if (rateLimit is null)
        {
            failures.Add($"{RateLimitPath} is required.");
        }
        else
        {
            if (rateLimit.PermitLimit is < 1 or > RefundRateLimitOptions.MaxPermitLimit)
            {
                failures.Add($"{RateLimitPath}:{nameof(RefundRateLimitOptions.PermitLimit)} must be between 1 and {RefundRateLimitOptions.MaxPermitLimit}.");
            }

            if (rateLimit.Window <= TimeSpan.Zero || rateLimit.Window > RefundRateLimitOptions.MaxWindow)
            {
                failures.Add($"{RateLimitPath}:{nameof(RefundRateLimitOptions.Window)} must be more than zero and at most {RefundRateLimitOptions.MaxWindow}.");
            }
        }

        var execution = options.Execution;
        if (execution is null)
        {
            failures.Add($"{RefundExecutionOptions.SectionName} is required.");
        }
        else
        {
            if (execution.PollInterval < RefundExecutionOptions.MinPollInterval || execution.PollInterval > RefundExecutionOptions.MaxPollInterval)
            {
                failures.Add($"{RefundExecutionOptions.SectionName}:{nameof(RefundExecutionOptions.PollInterval)} must be between {RefundExecutionOptions.MinPollInterval} and {RefundExecutionOptions.MaxPollInterval}.");
            }

            if (execution.BatchSize is < 1 or > RefundExecutionOptions.MaxBatchSize)
            {
                failures.Add($"{RefundExecutionOptions.SectionName}:{nameof(RefundExecutionOptions.BatchSize)} must be between 1 and {RefundExecutionOptions.MaxBatchSize}.");
            }

            if (execution.RequestTimeout <= TimeSpan.Zero || execution.RequestTimeout > RefundExecutionOptions.MaxRequestTimeout)
            {
                failures.Add($"{RefundExecutionOptions.SectionName}:{nameof(RefundExecutionOptions.RequestTimeout)} must be more than zero and at most {RefundExecutionOptions.MaxRequestTimeout}.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    // \z rather than $: $ also matches before a trailing newline.
    [GeneratedRegex(@"^[A-Z]{3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyPattern();
}
