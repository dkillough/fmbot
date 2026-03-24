using System;
using FMBot.Domain.Enums;
using FMBot.Domain.Models;

namespace FMBot.Persistence.Domain.Models;

public class AutoPost
{
    public int Id { get; set; }

    public int GuildId { get; set; }

    public AutoPostType AutoPostType { get; set; }

    public TimePeriod TimePeriod { get; set; }

    /// <summary>
    /// Stored as int matching FMBot.Bot.Models.OrderType (1=Playcount, 2=Listeners)
    /// </summary>
    public int OrderType { get; set; }

    public AutoPostFrequency Frequency { get; set; }

    public int UtcHour { get; set; }

    public int? DayOfWeek { get; set; }

    public int? DayOfMonth { get; set; }

    public ulong DiscordWebhookId { get; set; }

    public string WebhookToken { get; set; }

    public ulong? DiscordThreadId { get; set; }

    public DateTime NextPostTime { get; set; }

    public DateTime? LastPosted { get; set; }

    public bool IsActive { get; set; }

    public int CreatedByUserId { get; set; }

    public DateTime Created { get; set; }

    public Guild Guild { get; set; }
}
