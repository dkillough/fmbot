using System;
using System.IO;
using System.Threading.Tasks;
using FMBot.Bot.Attributes;
using FMBot.Bot.Extensions;
using FMBot.Bot.Models;
using FMBot.Bot.Services;
using FMBot.Bot.Services.Guild;
using FMBot.Domain.Enums;
using FMBot.Domain.Models;
using FMBot.Persistence.Domain.Models;
using NetCord;
using NetCord.Gateway;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;

namespace FMBot.Bot.SlashCommands;

[SlashCommand("autopost", "Automated server chart posting")]
public class AutoPostSlashCommands(
    AutoPostService autoPostService,
    GuildService guildService,
    UserService userService)
    : ApplicationCommandModule<ApplicationCommandContext>
{
    [SubSlashCommand("add", "Set up an automated server chart post in this channel")]
    [GuildOnly]
    [RequiresIndex]
    [ServerStaffOnly]
    public async Task AddAutoPostAsync(
        [SlashCommandParameter(Name = "type", Description = "Type of chart to post")]
        AutoPostType chartType,
        [SlashCommandParameter(Name = "time-period", Description = "Time period for the chart")]
        PlayTimePeriod timePeriod = PlayTimePeriod.Weekly,
        [SlashCommandParameter(Name = "order", Description = "Order for chart (defaults to listeners)")]
        OrderType orderType = OrderType.Listeners,
        [SlashCommandParameter(Name = "frequency", Description = "How often to post (defaults to daily)")]
        AutoPostFrequency frequency = AutoPostFrequency.Daily,
        [SlashCommandParameter(Name = "utc-hour", Description = "Hour of day to post in UTC (0-23, defaults to 12)")]
        long utcHour = 12,
        [SlashCommandParameter(Name = "day-of-week", Description = "Day of week for weekly posts (0=Sun, 1=Mon, ..., 6=Sat)")]
        long? dayOfWeek = null,
        [SlashCommandParameter(Name = "day-of-month", Description = "Day of month for monthly posts (1-28, defaults to 1)")]
        long? dayOfMonth = null)
    {
        try
        {
            await RespondAsync(InteractionCallback.DeferredMessage(MessageFlags.Ephemeral));

            var guild = await guildService.GetGuildAsync(this.Context.Guild.Id);

            if (guild == null)
            {
                await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
                {
                    Content = "This server is not indexed yet. Please run `/index` first.",
                    Flags = MessageFlags.Ephemeral
                });
                return;
            }

            if (!guild.GuildFlags.HasValue || !guild.GuildFlags.Value.HasFlag(GuildFlags.AutoPostEnabled))
            {
                await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
                {
                    Content = "Auto-post is not enabled for this server. Contact .fmbot staff to request access.",
                    Flags = MessageFlags.Ephemeral
                });
                return;
            }

            if (utcHour < 0 || utcHour > 23)
            {
                await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
                {
                    Content = "UTC hour must be between 0 and 23.",
                    Flags = MessageFlags.Ephemeral
                });
                return;
            }

            if (frequency == AutoPostFrequency.Weekly && (dayOfWeek == null || dayOfWeek < 0 || dayOfWeek > 6))
            {
                await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
                {
                    Content = "For weekly posts, you must specify a day of week (0=Sunday, 1=Monday, ..., 6=Saturday).",
                    Flags = MessageFlags.Ephemeral
                });
                return;
            }

            if (frequency == AutoPostFrequency.Monthly && (dayOfMonth == null || dayOfMonth < 1 || dayOfMonth > 28))
            {
                await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
                {
                    Content = "For monthly posts, you must specify a day of month (1-28).",
                    Flags = MessageFlags.Ephemeral
                });
                return;
            }

            var permissions = await GuildService.GetGuildPermissionsAsync(this.Context);
            if (!permissions.HasFlag(Permissions.ManageWebhooks))
            {
                await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
                {
                    Content = "I need the **Manage Webhooks** permission to create auto-posts. Please add this permission to my role in Server Settings.",
                    Flags = MessageFlags.Ephemeral
                });
                return;
            }

            var domainTimePeriod = timePeriod switch
            {
                PlayTimePeriod.Weekly => TimePeriod.Weekly,
                PlayTimePeriod.Monthly => TimePeriod.Monthly,
                PlayTimePeriod.AllTime => TimePeriod.AllTime,
                _ => TimePeriod.Weekly
            };

            var avatarPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cache", "bot", "default-avatar.png");
            var avatarBytes = await File.ReadAllBytesAsync(avatarPath);

            var channelId = this.Context.Channel.Id;
            ulong? threadId = null;

            if (this.Context.Channel is GuildThread threadChannel)
            {
                if (!threadChannel.ParentId.HasValue)
                {
                    await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
                    {
                        Content = "Could not determine parent channel for this thread.",
                        Flags = MessageFlags.Ephemeral
                    });
                    return;
                }

                channelId = threadChannel.ParentId.Value;
                threadId = this.Context.Channel.Id;
            }

            var webhook = await this.Context.Client.Rest.CreateWebhookAsync(
                channelId,
                new WebhookProperties(".fmbot server charts")
                {
                    Avatar = new ImageProperties(ImageFormat.Png, avatarBytes)
                },
                new RestRequestProperties { AuditLogReason = "Created webhook for .fmbot auto-post." });

            var contextUser = await userService.GetUserSettingsAsync(this.Context.User);

            var autoPost = new AutoPost
            {
                GuildId = guild.GuildId,
                AutoPostType = chartType,
                TimePeriod = domainTimePeriod,
                OrderType = (int)orderType,
                Frequency = frequency,
                UtcHour = (int)utcHour,
                DayOfWeek = frequency == AutoPostFrequency.Weekly ? (int?)dayOfWeek : null,
                DayOfMonth = frequency == AutoPostFrequency.Monthly ? (int?)dayOfMonth : null,
                DiscordWebhookId = webhook.Id,
                WebhookToken = webhook.Token,
                DiscordThreadId = threadId,
                CreatedByUserId = contextUser?.UserId ?? 0,
            };

            var result = await autoPostService.AddAutoPost(autoPost);

            if (result == null)
            {
                await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
                {
                    Content = $"This server already has the maximum of {AutoPostService.MaxAutoPostsPerGuild} auto-posts. Remove one first with `/autopost remove`.",
                    Flags = MessageFlags.Ephemeral
                });
                return;
            }

            var typeLabel = chartType switch
            {
                AutoPostType.ServerTracks => "tracks",
                AutoPostType.ServerArtists => "artists",
                AutoPostType.ServerAlbums => "albums",
                _ => "charts"
            };

            var periodLabel = domainTimePeriod switch
            {
                TimePeriod.Weekly => "weekly",
                TimePeriod.Monthly => "monthly",
                TimePeriod.AllTime => "all time",
                _ => "weekly"
            };

            var frequencyLabel = frequency switch
            {
                AutoPostFrequency.Daily => $"daily at {utcHour}:00 UTC",
                AutoPostFrequency.Weekly => $"weekly on {(DayOfWeek)(int)dayOfWeek!} at {utcHour}:00 UTC",
                AutoPostFrequency.Monthly => $"monthly on day {dayOfMonth} at {utcHour}:00 UTC",
                _ => $"at {utcHour}:00 UTC"
            };

            await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
            {
                Content = $"Auto-post configured! This channel will receive **{periodLabel} server {typeLabel}** {frequencyLabel}.\n\n" +
                          $"To remove, run `/autopost remove` or delete the webhook in Server Settings > Integrations.",
                Flags = MessageFlags.Ephemeral
            });

            await this.Context.LogCommandUsedAsync(new ResponseModel { CommandResponse = CommandResponse.Ok }, userService);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService);
        }
    }

    [SubSlashCommand("remove", "Remove an auto-post for this server")]
    [GuildOnly]
    [RequiresIndex]
    [ServerStaffOnly]
    public async Task RemoveAutoPostAsync(
        [SlashCommandParameter(Name = "id", Description = "ID of the auto-post to remove (use /autopost info to see IDs)")]
        long autoPostId)
    {
        try
        {
            await RespondAsync(InteractionCallback.DeferredMessage(MessageFlags.Ephemeral));

            var guild = await guildService.GetGuildAsync(this.Context.Guild.Id);
            if (guild == null)
            {
                await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
                {
                    Content = "This server is not indexed.",
                    Flags = MessageFlags.Ephemeral
                });
                return;
            }

            var removed = await autoPostService.RemoveAutoPost((int)autoPostId, guild.GuildId);

            await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
            {
                Content = removed
                    ? $"Auto-post #{autoPostId} has been removed."
                    : $"No active auto-post with ID #{autoPostId} found for this server. Use `/autopost info` to see active auto-posts.",
                Flags = MessageFlags.Ephemeral
            });

            await this.Context.LogCommandUsedAsync(new ResponseModel { CommandResponse = removed ? CommandResponse.Ok : CommandResponse.NotFound }, userService);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService);
        }
    }

    [SubSlashCommand("info", "Show the current auto-post configuration")]
    [GuildOnly]
    [RequiresIndex]
    [ServerStaffOnly]
    public async Task AutoPostInfoAsync()
    {
        try
        {
            await RespondAsync(InteractionCallback.DeferredMessage(MessageFlags.Ephemeral));

            var guild = await guildService.GetGuildAsync(this.Context.Guild.Id);
            if (guild == null)
            {
                await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
                {
                    Content = "This server is not indexed.",
                    Flags = MessageFlags.Ephemeral
                });
                return;
            }

            var autoPosts = await autoPostService.GetAutoPostsForGuild(guild.GuildId);

            if (autoPosts == null || autoPosts.Count == 0)
            {
                await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
                {
                    Content = "No active auto-posts configured for this server.",
                    Flags = MessageFlags.Ephemeral
                });
                return;
            }

            var info = $"**Auto-Posts ({autoPosts.Count}/{AutoPostService.MaxAutoPostsPerGuild})**\n";

            foreach (var autoPost in autoPosts)
            {
                var typeLabel = autoPost.AutoPostType switch
                {
                    AutoPostType.ServerTracks => "Server Tracks",
                    AutoPostType.ServerArtists => "Server Artists",
                    AutoPostType.ServerAlbums => "Server Albums",
                    _ => "Unknown"
                };

                var periodLabel = autoPost.TimePeriod switch
                {
                    TimePeriod.Weekly => "Weekly",
                    TimePeriod.Monthly => "Monthly",
                    TimePeriod.AllTime => "All Time",
                    _ => "Weekly"
                };

                var orderLabel = autoPost.OrderType == (int)OrderType.Listeners ? "Listeners" : "Plays";

                var frequencyLabel = autoPost.Frequency switch
                {
                    AutoPostFrequency.Daily => $"Daily at {autoPost.UtcHour}:00 UTC",
                    AutoPostFrequency.Weekly => $"Weekly on {(DayOfWeek)(autoPost.DayOfWeek ?? 0)} at {autoPost.UtcHour}:00 UTC",
                    AutoPostFrequency.Monthly => $"Monthly on day {autoPost.DayOfMonth ?? 1} at {autoPost.UtcHour}:00 UTC",
                    _ => $"At {autoPost.UtcHour}:00 UTC"
                };

                var nextPostUnix = ((DateTimeOffset)autoPost.NextPostTime).ToUnixTimeSeconds();

                info += $"\n**#{autoPost.Id}** — {typeLabel} ({periodLabel}, {orderLabel})\n" +
                        $"Schedule: {frequencyLabel}\n" +
                        $"Next post: <t:{nextPostUnix}:F>\n" +
                        $"Last posted: {(autoPost.LastPosted.HasValue ? $"<t:{((DateTimeOffset)autoPost.LastPosted.Value).ToUnixTimeSeconds()}:R>" : "Never")}\n";
            }

            await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
            {
                Content = info,
                Flags = MessageFlags.Ephemeral
            });

            await this.Context.LogCommandUsedAsync(new ResponseModel { CommandResponse = CommandResponse.Ok }, userService);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService);
        }
    }

    [SubSlashCommand("test", "Immediately post a chart for preview")]
    [GuildOnly]
    [RequiresIndex]
    [ServerStaffOnly]
    public async Task TestAutoPostAsync(
        [SlashCommandParameter(Name = "id", Description = "ID of the auto-post to test (use /autopost info to see IDs, defaults to first)")]
        long? autoPostId = null)
    {
        try
        {
            await RespondAsync(InteractionCallback.DeferredMessage(MessageFlags.Ephemeral));

            var guild = await guildService.GetGuildAsync(this.Context.Guild.Id);
            if (guild == null)
            {
                await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
                {
                    Content = "This server is not indexed.",
                    Flags = MessageFlags.Ephemeral
                });
                return;
            }

            var autoPosts = await autoPostService.GetAutoPostsForGuild(guild.GuildId);

            if (autoPosts == null || autoPosts.Count == 0)
            {
                await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
                {
                    Content = "No active auto-posts configured for this server. Use `/autopost add` first.",
                    Flags = MessageFlags.Ephemeral
                });
                return;
            }

            var autoPost = autoPostId.HasValue
                ? autoPosts.Find(a => a.Id == (int)autoPostId.Value)
                : autoPosts[0];

            if (autoPost == null)
            {
                await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
                {
                    Content = $"No active auto-post with ID #{autoPostId} found. Use `/autopost info` to see active auto-posts.",
                    Flags = MessageFlags.Ephemeral
                });
                return;
            }

            autoPost.Guild = guild;

            await autoPostService.TestAutoPost(autoPost);

            await this.Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties
            {
                Content = $"Test post sent for auto-post #{autoPost.Id}! Check the configured channel.",
                Flags = MessageFlags.Ephemeral
            });

            await this.Context.LogCommandUsedAsync(new ResponseModel { CommandResponse = CommandResponse.Ok }, userService);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService);
        }
    }
}
