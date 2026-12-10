namespace Lab.FakeBank.Api;

/// <summary>Faults the fake bank injects on purpose. Every rate is a probability from 0 to 1, drawn from a seeded generator so a failing run can be replayed.</summary>
public sealed class ChaosSettings
{
    public int Seed { get; set; } = 1;

    /// <summary>Answers 503 before doing anything, so the caller must retry and nothing happened.</summary>
    public double FailBeforeRate { get; set; }

    /// <summary>Does the work and then answers 504, the worst case: the caller cannot know it happened.</summary>
    public double TimeoutAfterRate { get; set; }

    /// <summary>The transfer ends as failed instead of settled.</summary>
    public double RejectRate { get; set; }

    /// <summary>A webhook is delivered twice.</summary>
    public double DuplicateWebhookRate { get; set; }

    /// <summary>Webhooks of one batch are delivered in a shuffled order.</summary>
    public double ReorderRate { get; set; }

    /// <summary>A delivery attempt fails, and the event stays queued for the next round.</summary>
    public double WebhookFailRate { get; set; }

    /// <summary>How long a transfer stays pending before its final webhook is released.</summary>
    public int SettleDelayMs { get; set; }
}
