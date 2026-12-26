namespace Threadsmith.Models;

using Threadsmith.Core;

/// <summary>Shared multimodal admission and deferred byte resolution for compiled adapters.</summary>
public static class ModelImages
{
    /// <summary>Rejects unsupported content flags at the existing registration boundary.</summary>
    public static void ValidateConfiguration(ModelProviderConfiguration provider)
    {
        // Require a provider before checking its model capabilities.
        ArgumentNullException.ThrowIfNull(provider);

        // Validate the declared content types for every configured model.
        foreach (var model in provider.Models)
        {
            ModelContentTypesJsonConverter.Validate(model.SupportedInputContentTypes);
            ModelContentTypesJsonConverter.Validate(model.SupportedOutputContentTypes);

            // Reject native image output until this endpoint supports it.
            if (model.SupportedOutputContentTypes != ModelContentTypes.Text)
            {
                throw new InvalidOperationException("This endpoint has no verified native image output. SupportedOutputContentTypes must be Text.");
            }
        }
    }

    /// <summary>Conservative high-detail allowance, independent of base64 transport size.</summary>
    public static int EstimateTokens(ImageArtifact image)
    {
        ArgumentNullException.ThrowIfNull(image);

        // Includes the largest documented tile schedule (4o-mini: 2833 base,
        // 5667/tile), before any provider downscaling, and patch-based models.
        var tiles = checked(2833 + (((image.Width + 511) / 512) * ((image.Height + 511) / 512) * 5667));
        var patches = checked(2048 + (((image.Width + 31) / 32) * ((image.Height + 31) / 32) * 3));
        return Math.Max(tiles, patches);
    }

    /// <summary>Estimates image context pressure for a known provider model, not hard-capacity admission.</summary>
    /// <param name="image">Image metadata admitted by the host.</param>
    /// <param name="modelName">Provider-facing model ID, not a configured profile name or alias.</param>
    /// <remarks>
    /// Uses high detail, independent of encoded byte size. OpenAI schedules follow the Images and Vision
    /// guide: https://platform.openai.com/docs/guides/images-vision#calculating-costs .
    /// GPT-5, GPT-5.1 through GPT-5.6, and their Codex variants use the GPT-5 high-detail tile allowance
    /// (70 base, 140 per tile) as a pressure approximation, not a billing guarantee.
    /// Mini/nano patch schedules take precedence. Tile estimates fit within 2048 pixels, then reduce
    /// the short side to at most 768; they never upscale. Patch estimates cap the original 32-pixel
    /// patch count at 1536 before the model multiplier; they do not reproduce the provider's exact
    /// aspect-ratio rounding during resize.
    /// Claude 3, 4 and 5 families use the vision guide's approximate pixels/750 schedule after a
    /// 1568-pixel long-side and 1.15-megapixel resize:
    /// https://docs.anthropic.com/en/docs/build-with-claude/vision .
    /// These are proactive pressure estimates only. Unknown names retain <see cref="EstimateTokens"/>.
    /// </remarks>
    public static int EstimatePressureTokens(ImageArtifact image, string? modelName)
    {
        ArgumentNullException.ThrowIfNull(image);

        // Accept explicit router namespaces, but do not infer a model from a profile alias.
        var model = modelName?.Trim().ToLowerInvariant() ?? string.Empty;

        // Remove the explicit OpenAI router namespace.
        if (model.StartsWith("openai/", StringComparison.Ordinal))
        {
            model = model[7..];
        }

        // Remove the explicit Anthropic router namespace.
        else if (model.StartsWith("anthropic/", StringComparison.Ordinal))
        {
            model = model[10..];
        }

        // Apply patch multipliers before matching the larger GPT families.
        var patchMultiplier = model switch
        {
            _ when MatchesModelFamily(model, "gpt-4.1-mini") || MatchesModelFamily(model, "gpt-5-mini")
                || MatchesModelFamily(model, "gpt-5.4-mini") => 1.62,
            _ when MatchesModelFamily(model, "gpt-4.1-nano") || MatchesModelFamily(model, "gpt-5-nano")
                || MatchesModelFamily(model, "gpt-5.4-nano") => 2.46,
            _ when MatchesModelFamily(model, "o4-mini") => 1.72,
            _ => 0,
        };

        // Apply the selected patch multiplier with the documented patch cap.
        if (patchMultiplier > 0)
        {
            var patches = Math.Min(1536, Math.Ceiling(image.Width / 32d) * Math.Ceiling(image.Height / 32d));
            return Math.Max(1, (int)Math.Ceiling(patches * patchMultiplier));
        }

        // Keep Claude's resized pixel estimate bounded and independent of transport bytes.
        if (MatchesModelFamily(model, "claude-3") || MatchesModelFamily(model, "claude-opus-4")
            || MatchesModelFamily(model, "claude-sonnet-4") || MatchesModelFamily(model, "claude-haiku-4")
            || MatchesModelFamily(model, "claude-opus-5") || MatchesModelFamily(model, "claude-sonnet-5")
            || MatchesModelFamily(model, "claude-fable-5"))
        {
            var scale = Math.Min(1d, 1568d / Math.Max(image.Width, image.Height));
            scale = Math.Min(scale, Math.Sqrt(1_150_000d / ((double)image.Width * image.Height)));
            return Math.Max(1, (int)Math.Ceiling(image.Width * scale * image.Height * scale / 750));
        }

        // Select high-detail tile rates. Unrecognized models keep the conservative estimate.
        var (baseTokens, tileTokens) = model switch
        {
            _ when MatchesModelFamily(model, "gpt-4o-mini") => (2833, 5667),
            _ when MatchesModelFamily(model, "gpt-4o") || MatchesModelFamily(model, "gpt-4.1")
                || MatchesModelFamily(model, "o1") || MatchesModelFamily(model, "o3") => (85, 170),
            _ when MatchesModelFamily(model, "gpt-5") || MatchesModelFamily(model, "gpt-5.1")
                || MatchesModelFamily(model, "gpt-5.2") || MatchesModelFamily(model, "gpt-5.3")
                || MatchesModelFamily(model, "gpt-5.4") || MatchesModelFamily(model, "gpt-5.5")
                || MatchesModelFamily(model, "gpt-5.6") => (70, 140),
            _ => (0, 0),
        };

        // Retain the conservative allowance for unknown model families.
        if (tileTokens == 0)
        {
            return EstimateTokens(image);
        }

        // Resize only downward so even wide screenshots stay within eight 512-pixel tiles.
        var tileScale = Math.Min(1d, 2048d / Math.Max(image.Width, image.Height));
        tileScale = Math.Min(tileScale, 768d / Math.Min(image.Width, image.Height));
        var tiles = (int)(Math.Ceiling(image.Width * tileScale / 512) * Math.Ceiling(image.Height * tileScale / 512));
        return baseTokens + (tiles * tileTokens);
    }

    /// <summary>Checks capabilities, role, privacy and aggregate transport bounds before reading bytes.</summary>
    public static void Validate(ModelStreamRequest request, ModelProfile profile)
    {
        // Collect only image parts that the model will receive.
        var parts = request.Messages.SelectMany(message => message.Content.Where(part => part.IsModelVisible && part.Kind == ModelContentPartKind.Image)
            .Select(part => (message.Role, Part: part))).ToArray();

        // Skip image-specific admission when the request has no visible images.
        if (parts.Length == 0)
        {
            return;
        }

        // Require explicit image-input support in the selected profile.
        if ((profile.SupportedInputContentTypes & ModelContentTypes.Image) == 0)
        {
            throw new ModelProviderException($"Model '{profile.Name}' does not enable Image input. Select a verified image-capable model or remove the attachment.");
        }

        // Require privacy policy to permit unredacted image content.
        if (profile.SensitiveDataPolicy != ModelSensitiveDataPolicy.Allowed)
        {
            throw new ModelProviderException("Images cannot be text-redacted. The selected model must allow sensitive content.");
        }

        // Admit supported roles and raster metadata before applying aggregate transport bounds.
        long bytes = 0;

        // Check each image before adding its encoded byte count.
        foreach (var (role, part) in parts)
        {
            // Reject unsupported roles, malformed metadata, and mixed text payloads.
            if (role is not (ModelMessageRole.User or ModelMessageRole.Tool) || part.Image is not { } image
                || image.MediaType is not ("image/png" or "image/jpeg") || image.ByteLength is <= 0 or > ImageArtifactLimits.MaximumBytes
                || image.Width is <= 0 or > ImageArtifactLimits.MaximumDimension || image.Height is <= 0 or > ImageArtifactLimits.MaximumDimension
                || (long)image.Width * image.Height > ImageArtifactLimits.MaximumPixels || part.Content.Length != 0)
            {
                throw new ModelProviderException("Image content has invalid metadata or an unsupported message role.");
            }

            bytes += image.ByteLength;
        }

        // Enforce aggregate count and byte limits after validating each image.
        if (parts.Length > ImageArtifactLimits.MaximumCount || bytes > ImageArtifactLimits.MaximumRequestBytes)
        {
            throw new ModelProviderException("Image request exceeds 8 images or 20 MiB of encoded content. Remove attachments or start a new session.");
        }
    }

    /// <summary>Resolves only admitted references at the adapter boundary, after capacity checks.</summary>
    public static async Task<ModelStreamRequest> ResolveAsync(ModelStreamRequest request, ModelProfile profile, CancellationToken cancellationToken = default)
    {
        // Admit references before allocating their resolved payload map.
        Validate(request, profile);
        var images = request.Messages.SelectMany(message => message.Content)
            .Where(part => part.IsModelVisible && part.Kind == ModelContentPartKind.Image)
            .Select(part => part.Image ?? throw new ModelProviderException("Missing image descriptor.")).ToArray();
        var data = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);

        // Resolve each admitted artifact once without retaining duplicate byte payloads.
        foreach (var image in images)
        {
            // Resolve each distinct artifact only on its first occurrence.
            if (!data.ContainsKey(image.Id))
            {
                var resolve = request.ResolveImageAsync ?? throw new ModelProviderException("Image artifact resolution is unavailable. Read or paste the image again.");
                data.Add(image.Id, await resolve(image, cancellationToken));
            }
        }

        // Return a new request with the admitted payloads attached.
        return request with { ImageData = data };
    }

    /// <summary>Returns transport base64, or a digest placeholder for credential-free preparation.</summary>
    public static string GetBase64(ModelStreamRequest request, ImageArtifact image)
    {
        // Encode resolved bytes or retain the digest placeholder during preparation.
        return request.ImageData.TryGetValue(image.Id, out var bytes)
            ? Convert.ToBase64String(bytes.Span)
            : "sha256:" + image.ContentHash;
    }

    /// <summary>Appends ordered image references without encoding them into text.</summary>
    // Keep the original content when no image references are supplied.
    public static IReadOnlyList<ModelContentPart> Append(IReadOnlyList<ModelContentPart> content, IReadOnlyList<ImageArtifact>? images)
        => images is null or { Count: 0 } ? content : [.. content, .. images.Select(image => new ModelContentPart { Kind = ModelContentPartKind.Image, Image = image })];

    private static bool MatchesModelFamily(string model, string family)
    {
        // Reject names outside the requested model family.
        if (!model.StartsWith(family, StringComparison.Ordinal))
        {
            return false;
        }

        // Routers may use dotted Claude versions (4.6 instead of 4-6) and routing suffixes.
        var suffix = model.AsSpan(family.Length);
        return suffix.IsEmpty || suffix[0] is '-' or ':'
            || (suffix is ['.', >= '0' and <= '9', ..] && family.StartsWith("claude-", StringComparison.Ordinal));
    }
}
