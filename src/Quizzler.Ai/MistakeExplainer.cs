using System.Runtime.CompilerServices;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;

namespace Quizzler.Ai;

/// <summary>A failure the user should see (bad key, no network, rate limit), with a message written for them.</summary>
public sealed class ExplainException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Streams Claude's in-depth explanation of an answered card. One request per click; nothing is stored.</summary>
public interface IMistakeExplainer
{
    IAsyncEnumerable<string> ExplainAsync(MistakeRequest request, CancellationToken cancellationToken = default);

    /// <summary>One message with its own system prompt (e.g. marking a written answer, see <see cref="AnswerAssessor"/>).</summary>
    IAsyncEnumerable<string> AskAsync(string system, string message, CancellationToken cancellationToken = default) =>
        throw new ExplainException("This way of reaching Claude can't mark answers.");
}

/// <param name="baseUrl">Tests only: send requests to a local listener instead of the real API.</param>
public sealed class ClaudeMistakeExplainer(string apiKey, string? baseUrl = null) : IMistakeExplainer
{
    public const string Model = "claude-opus-5-5";

    public IAsyncEnumerable<string> ExplainAsync(MistakeRequest request, CancellationToken cancellationToken = default) =>
        StreamAsync(MistakePrompt.System, MistakePrompt.BuildConversation(request), cancellationToken);

    public IAsyncEnumerable<string> AskAsync(string system, string message, CancellationToken cancellationToken = default) =>
        StreamAsync(system, [(true, message)], cancellationToken);

    private async IAsyncEnumerable<string> StreamAsync(string system, IReadOnlyList<(bool IsUser, string Text)> conversation,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var client = baseUrl is null ? new AnthropicClient { ApiKey = apiKey } : new AnthropicClient { ApiKey = apiKey, BaseUrl = baseUrl };
        var parameters = new MessageCreateParams
        {
            Model = Model,
            MaxTokens = 8000,
            // An in-depth explanation with a correct demo needs some thought; medium keeps the wait reasonable.
            OutputConfig = new BetaOutputConfig { Effort = Effort.Medium },
            // If a safety classifier declines (unlikely for flashcards), the API retries on a fallback model in the same call.
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            System = system,
            Messages = conversation
                .Select(m => m.IsUser
                    ? (BetaMessageParam)new BetaUserMessageParam { Content = m.Text }
                    : new BetaAssistantMessageParam { Content = m.Text })
                .ToList(),
        };

        var stream = client.Beta.Messages.CreateStreaming(parameters, cancellationToken).GetAsyncEnumerator(cancellationToken);
        var any = false;
        try
        {
            while (true)
            {
                BetaRawMessageStreamEvent e;
                try
                {
                    if (!await stream.MoveNextAsync()) break;
                    e = stream.Current;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw Friendly(ex);
                }

                if (e.TryPickContentBlockDelta(out var delta) && delta.Delta.TryPickText(out var text))
                {
                    any = true;
                    yield return text.Text;
                }
                else if (e.TryPickDelta(out var messageDelta) && messageDelta.Delta.StopReason is { } reason && reason == "refusal")
                {
                    throw new ExplainException("Claude declined to answer this one.");
                }
            }
        }
        finally
        {
            await stream.DisposeAsync();
        }

        if (!any) throw new ExplainException("Claude returned an empty answer. Try again.");
    }

    private static ExplainException Friendly(Exception ex) => ex switch
    {
        AnthropicUnauthorizedException => new("The Anthropic API key was rejected. Check it in Settings.", ex),
        AnthropicRateLimitException => new("Rate limited by the Anthropic API. Wait a minute and try again.", ex),
        Anthropic5xxException => new("The Anthropic API is having trouble right now. Try again shortly.", ex),
        AnthropicIOException or HttpRequestException => new("Couldn't reach the Anthropic API. Check your connection.", ex),
        AnthropicApiException api => new($"The Anthropic API returned an error: {api.Message}", ex),
        _ => new($"Something went wrong asking Claude: {ex.Message}", ex),
    };
}
