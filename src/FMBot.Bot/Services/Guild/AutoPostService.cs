using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FMBot.Bot.Extensions;
using FMBot.Bot.Models;
using FMBot.Bot.Resources;
using FMBot.Bot.Services.WhoKnows;
using FMBot.Domain.Enums;
using FMBot.Domain.Models;
using FMBot.Persistence.Domain.Models;
using FMBot.Persistence.EntityFrameWork;
using Microsoft.EntityFrameworkCore;
using NetCord;
using NetCord.Rest;
using Serilog;

namespace FMBot.Bot.Services.Guild;

public class AutoPostService
{
    private readonly IDbContextFactory<FMBotDbContext> _contextFactory;
    private readonly PlayService _playService;
    private readonly WhoKnowsTrackService _whoKnowsTrackService;
    private readonly WhoKnowsArtistService _whoKnowsArtistService;
    private readonly WhoKnowsAlbumService _whoKnowsAlbumService;
    private readonly GuildService _guildService;

    public AutoPostService(
        IDbContextFactory<FMBotDbContext> contextFactory,
        PlayService playService,
        WhoKnowsTrackService whoKnowsTrackService,
        WhoKnowsArtistService whoKnowsArtistService,
        WhoKnowsAlbumService whoKnowsAlbumService,
        GuildService guildService)
    {
        this._contextFactory = contextFactory;
        this._playService = playService;
        this._whoKnowsTrackService = whoKnowsTrackService;
        this._whoKnowsArtistService = whoKnowsArtistService;
        this._whoKnowsAlbumService = whoKnowsAlbumService;
        this._guildService = guildService;
    }

    public async Task ProcessDueAutoPostsAsync()
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var now = DateTime.UtcNow;
        var duePosts = await db.AutoPosts
            .AsQueryable()
            .Include(a => a.Guild)
            .Where(a => a.IsActive && a.NextPostTime <= now)
            .Where(a => a.Guild.GuildFlags.HasValue &&
                        a.Guild.GuildFlags.Value.HasFlag(GuildFlags.AutoPostEnabled))
            .ToListAsync();

        if (duePosts.Count == 0)
        {
            return;
        }

        Log.Information("AutoPost: Processing {count} due auto-posts", duePosts.Count);

        foreach (var autoPost in duePosts)
        {
            try
            {
                await BuildAndPostChart(autoPost);

                autoPost.LastPosted = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc);
                autoPost.NextPostTime = CalculateNextPostTime(autoPost);
            }
            catch (Exception e)
            {
                if (e.Message.Contains("Unknown Webhook", StringComparison.OrdinalIgnoreCase))
                {
                    Log.Information("AutoPost: Removing auto-post {id} for guild {guildId} - webhook no longer exists",
                        autoPost.Id, autoPost.GuildId);
                    autoPost.IsActive = false;
                }
                else
                {
                    Log.Error(e, "AutoPost: Error processing auto-post {id} for guild {guildId}",
                        autoPost.Id, autoPost.GuildId);
                    autoPost.NextPostTime = CalculateNextPostTime(autoPost);
                }
            }
        }

        await db.SaveChangesAsync();
    }

    private async Task BuildAndPostChart(AutoPost autoPost)
    {
        var guildName = autoPost.Guild?.Name ?? "Unknown Server";
        var orderType = (OrderType)autoPost.OrderType;
        var timePeriod = autoPost.TimePeriod;

        var timeDescription = timePeriod switch
        {
            TimePeriod.Weekly => "weekly",
            TimePeriod.Monthly => "monthly",
            TimePeriod.AllTime => "all time",
            _ => "weekly"
        };

        string description;
        string typeLabel;

        switch (autoPost.AutoPostType)
        {
            case AutoPostType.ServerTracks:
                typeLabel = "tracks";
                description = await BuildTrackChart(autoPost.GuildId, timePeriod, orderType);
                break;
            case AutoPostType.ServerArtists:
                typeLabel = "artists";
                description = await BuildArtistChart(autoPost.GuildId, timePeriod, orderType);
                break;
            case AutoPostType.ServerAlbums:
                typeLabel = "albums";
                description = await BuildAlbumChart(autoPost.GuildId, timePeriod, orderType);
                break;
            default:
                return;
        }

        if (string.IsNullOrEmpty(description))
        {
            Log.Information("AutoPost: No data for auto-post {id} in guild {guildId}", autoPost.Id, autoPost.GuildId);
            return;
        }

        var title = $"Top {timeDescription} {typeLabel} in {guildName}";
        var orderLabel = orderType == OrderType.Listeners ? "listeners" : "plays";
        var footer = $"Ordered by {orderLabel} · Automated by .fmbot";

        var container = new ComponentContainerProperties();
        container.WithAccentColor(DiscordConstants.LastFmColorRed);
        container.WithTextDisplay($"**{title}**\n\n{description}");
        container.WithSeparator();
        container.WithTextDisplay($"-# {footer}");

        var webhookClient = new WebhookClient(autoPost.DiscordWebhookId, autoPost.WebhookToken);
        try
        {
            await webhookClient.ExecuteAsync(new WebhookMessageProperties()
                .WithComponents(new IMessageComponentProperties[] { container })
                .WithFlags(MessageFlags.IsComponentsV2)
                .WithAllowedMentions(AllowedMentionsProperties.None), threadId: autoPost.DiscordThreadId);
        }
        finally
        {
            webhookClient.Dispose();
        }
    }

    private async Task<string> BuildTrackChart(int guildId, TimePeriod timePeriod, OrderType orderType)
    {
        ICollection<GuildTrack> tracks;

        if (timePeriod == TimePeriod.AllTime)
        {
            tracks = await this._whoKnowsTrackService.GetTopAllTimeTracksForGuild(guildId, orderType, null);
        }
        else
        {
            var days = GetDaysForTimePeriod(timePeriod);
            var plays = await this._playService.GetGuildUsersPlays(guildId, days);
            var startDate = DateTime.UtcNow.AddDays(-days);
            tracks = PlayService.GetGuildTopTracks(plays, startDate, orderType, null);
        }

        if (tracks == null || tracks.Count == 0)
        {
            return null;
        }

        var sb = new StringBuilder();
        var counter = 1;
        foreach (var track in tracks.Take(12))
        {
            var line = orderType == OrderType.Listeners
                ? $"`{track.ListenerCount}` · **{track.ArtistName}** - **{track.TrackName}** · *{track.TotalPlaycount} {StringExtensions.GetPlaysString(track.TotalPlaycount)}*"
                : $"`{track.TotalPlaycount}` · **{track.ArtistName}** - **{track.TrackName}** · *{track.ListenerCount} {StringExtensions.GetListenersString(track.ListenerCount)}*";
            sb.AppendLine(line);
            counter++;
        }

        return sb.ToString();
    }

    private async Task<string> BuildArtistChart(int guildId, TimePeriod timePeriod, OrderType orderType)
    {
        ICollection<GuildArtist> artists;

        if (timePeriod == TimePeriod.AllTime)
        {
            artists = await this._whoKnowsArtistService.GetTopAllTimeArtistsForGuild(guildId, orderType);
        }
        else
        {
            var days = GetDaysForTimePeriod(timePeriod);
            var plays = await this._playService.GetGuildUsersPlays(guildId, days);
            var startDate = DateTime.UtcNow.AddDays(-days);
            artists = PlayService.GetGuildTopArtists(plays, startDate, orderType);
        }

        if (artists == null || artists.Count == 0)
        {
            return null;
        }

        var sb = new StringBuilder();
        foreach (var artist in artists.Take(12))
        {
            var line = orderType == OrderType.Listeners
                ? $"`{artist.ListenerCount}` · **{artist.ArtistName}** · *{artist.TotalPlaycount} {StringExtensions.GetPlaysString(artist.TotalPlaycount)}*"
                : $"`{artist.TotalPlaycount}` · **{artist.ArtistName}** · *{artist.ListenerCount} {StringExtensions.GetListenersString(artist.ListenerCount)}*";
            sb.AppendLine(line);
        }

        return sb.ToString();
    }

    private async Task<string> BuildAlbumChart(int guildId, TimePeriod timePeriod, OrderType orderType)
    {
        ICollection<GuildAlbum> albums;

        if (timePeriod == TimePeriod.AllTime)
        {
            albums = await this._whoKnowsAlbumService.GetTopAllTimeAlbumsForGuild(guildId, orderType, null);
        }
        else
        {
            var days = GetDaysForTimePeriod(timePeriod);
            var plays = await this._playService.GetGuildUsersPlays(guildId, days);
            var startDate = DateTime.UtcNow.AddDays(-days);
            albums = PlayService.GetGuildTopAlbums(plays, startDate, orderType, null);
        }

        if (albums == null || albums.Count == 0)
        {
            return null;
        }

        var sb = new StringBuilder();
        foreach (var album in albums.Take(12))
        {
            var line = orderType == OrderType.Listeners
                ? $"`{album.ListenerCount}` · **{album.ArtistName}** - **{album.AlbumName}** · *{album.TotalPlaycount} {StringExtensions.GetPlaysString(album.TotalPlaycount)}*"
                : $"`{album.TotalPlaycount}` · **{album.ArtistName}** - **{album.AlbumName}** · *{album.ListenerCount} {StringExtensions.GetListenersString(album.ListenerCount)}*";
            sb.AppendLine(line);
        }

        return sb.ToString();
    }

    public static DateTime CalculateNextPostTime(AutoPost autoPost)
    {
        var now = DateTime.UtcNow;
        var nextTime = new DateTime(now.Year, now.Month, now.Day, autoPost.UtcHour, 0, 0, DateTimeKind.Utc);

        if (autoPost.Frequency == AutoPostFrequency.Daily)
        {
            if (nextTime <= now)
            {
                nextTime = nextTime.AddDays(1);
            }
        }
        else if (autoPost.Frequency == AutoPostFrequency.Weekly)
        {
            var targetDay = (System.DayOfWeek)(autoPost.DayOfWeek ?? 0);
            var daysUntilTarget = ((int)targetDay - (int)now.DayOfWeek + 7) % 7;

            if (daysUntilTarget == 0 && nextTime <= now)
            {
                daysUntilTarget = 7;
            }

            nextTime = nextTime.AddDays(daysUntilTarget);
        }
        else if (autoPost.Frequency == AutoPostFrequency.Monthly)
        {
            var targetDay = autoPost.DayOfMonth ?? 1;
            nextTime = new DateTime(now.Year, now.Month, Math.Min(targetDay, DateTime.DaysInMonth(now.Year, now.Month)), autoPost.UtcHour, 0, 0, DateTimeKind.Utc);

            if (nextTime <= now)
            {
                var nextMonth = now.AddMonths(1);
                nextTime = new DateTime(nextMonth.Year, nextMonth.Month, Math.Min(targetDay, DateTime.DaysInMonth(nextMonth.Year, nextMonth.Month)), autoPost.UtcHour, 0, 0, DateTimeKind.Utc);
            }
        }

        return nextTime;
    }

    private static int GetDaysForTimePeriod(TimePeriod timePeriod)
    {
        return timePeriod switch
        {
            TimePeriod.Weekly => 7,
            TimePeriod.Monthly => 30,
            _ => 7
        };
    }

    public const int MaxAutoPostsPerGuild = 5; // WARNING MAGIC NUMBER should add config somewhere @ dk

    public async Task<List<AutoPost>> GetAutoPostsForGuild(int guildId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        return await db.AutoPosts
            .AsQueryable()
            .Where(a => a.GuildId == guildId && a.IsActive)
            .OrderBy(a => a.Created)
            .ToListAsync();
    }

    public async Task<AutoPost> AddAutoPost(AutoPost autoPost)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var existingCount = await db.AutoPosts
            .AsQueryable()
            .CountAsync(a => a.GuildId == autoPost.GuildId && a.IsActive);

        if (existingCount >= MaxAutoPostsPerGuild)
        {
            return null;
        }

        autoPost.Created = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc);
        autoPost.IsActive = true;
        autoPost.NextPostTime = CalculateNextPostTime(autoPost);

        await db.AutoPosts.AddAsync(autoPost);
        await db.SaveChangesAsync();

        return autoPost;
    }

    public async Task TestAutoPost(AutoPost autoPost)
    {
        await BuildAndPostChart(autoPost);
    }

    public async Task<bool> RemoveAutoPost(int autoPostId, int guildId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var existing = await db.AutoPosts
            .AsQueryable()
            .FirstOrDefaultAsync(a => a.Id == autoPostId && a.GuildId == guildId && a.IsActive);

        if (existing == null)
        {
            return false;
        }

        existing.IsActive = false;
        await db.SaveChangesAsync();
        return true;
    }
}
