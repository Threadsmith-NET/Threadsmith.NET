namespace Threadsmith.Telemetry;

using Threadsmith.Core;

/// <summary>Applies the host text policy before clarification content is retained or replayed.</summary>
public static class UserQuestionSanitizer
{
    /// <summary>Copies and sanitizes display content without changing correlation identities.</summary>
    public static UserQuestionRequest Sanitize(UserQuestionRequest request, IOutputSanitizer sanitizer)
    {
        // Validate the original request before copying its display content.
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(sanitizer);
        UserQuestionValidation.ValidateQuestions(request.Questions);

        // Recheck question bounds only if sanitization changes the text.
        var safe = CopyRequest(request, sanitizer, out var changed);
        if (changed)
        {
            UserQuestionValidation.ValidateQuestions(safe.Questions);
        }

        return safe;
    }

    /// <summary>Sanitizes submitted answers before terminal selection, publication or retention.</summary>
    public static UserQuestionResult Sanitize(UserQuestionRequest request, UserQuestionResult result, IOutputSanitizer sanitizer)
    {
        // Validate the submitted answers against the original request.
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(sanitizer);
        ValidateResult(request, result);

        // Revalidate the copied answers only when their text changes.
        var safe = CopyResult(result, sanitizer, out var changed);
        if (changed)
        {
            ValidateResult(request, safe);
        }

        return safe;
    }

    /// <summary>Validates and sanitizes a replayed lifecycle once, rechecking bounds only when text changes.</summary>
    public static UserQuestionStateChanged Sanitize(UserQuestionStateChanged state, IOutputSanitizer sanitizer)
    {
        // Validate the replayed lifecycle and its original request/result pairing.
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(state.Request);
        ArgumentNullException.ThrowIfNull(state.Result);
        ArgumentNullException.ThrowIfNull(sanitizer);
        ValidateResult(state.Request, state.Result);

        // Sanitize both sides and recheck their pairing only when content changes.
        var request = CopyRequest(state.Request, sanitizer, out var requestChanged);
        var result = CopyResult(state.Result, sanitizer, out var resultChanged);
        if (requestChanged || resultChanged)
        {
            ValidateResult(request, result);
        }

        return state with { Request = request, Result = result };
    }

    private static void ValidateResult(UserQuestionRequest request, UserQuestionResult result)
    {
        // Reject undefined outcomes and answers attached to non-answered results.
        ArgumentNullException.ThrowIfNull(result.Answers);
        if (!Enum.IsDefined(result.Status) || (result.Status != UserQuestionStatus.Answered && result.Answers.Count != 0))
        {
            throw new ArgumentException("Invalid clarification outcome.", nameof(result));
        }

        // Answer validation includes request validation, including both serialized byte bounds.
        if (result.Status == UserQuestionStatus.Answered)
        {
            UserQuestionValidation.ValidateAnswers(request.Questions, result.Answers);
        }
        else
        {
            UserQuestionValidation.ValidateQuestions(request.Questions);
        }
    }

    private static UserQuestionRequest CopyRequest(UserQuestionRequest request, IOutputSanitizer sanitizer, out bool changed)
    {
        // Copy question display text while preserving validated correlation identities.
        var textChanged = false;
        var questions = request.Questions.Select(question =>
        {
            // Sanitize the prompt and track whether its content changed.
            ValidateIdentity(question.Id, sanitizer);
            var prompt = sanitizer.Sanitize(question.Prompt);
            textChanged |= prompt != question.Prompt;

            // Sanitize option labels without changing their validated identifiers.
            var options = question.Options.Select(option =>
            {
                ValidateIdentity(option.Id, sanitizer);
                var label = sanitizer.Sanitize(option.Label);
                textChanged |= label != option.Label;
                return option with { Label = label };
            }).ToArray();

            // Retain the sanitized prompt and options on the copied question.
            return question with { Prompt = prompt, Options = options };
        }).ToArray();

        // Publish the accumulated change flag with the copied request.
        changed = textChanged;
        return request with { Questions = questions };
    }

    private static UserQuestionResult CopyResult(UserQuestionResult result, IOutputSanitizer sanitizer, out bool changed)
    {
        // Copy answer text while retaining nulls and all correlation fields.
        var textChanged = false;
        var answers = result.Answers.Select(answer =>
        {
            var text = answer.Text is null ? null : sanitizer.Sanitize(answer.Text);
            textChanged |= text != answer.Text;
            return answer with { Text = text };
        }).ToArray();

        // Publish the accumulated change flag with the copied result.
        changed = textChanged;
        return result with { Answers = answers };
    }

    private static void ValidateIdentity(string identity, IOutputSanitizer sanitizer)
    {
        if (sanitizer.Sanitize(identity) != identity)
        {
            throw new ArgumentException("Clarification identifiers cannot contain sensitive content.");
        }
    }
}
