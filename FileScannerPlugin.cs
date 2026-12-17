using System.Collections.Concurrent;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;

namespace Chronicle.Plugin.FileScanner;

/// <summary>
/// Built-in file scanner plugin. Discovers media files in local directories,
/// parses filenames, reads embedded tags (ID3, Vorbis, MP4, MKV), and returns
/// <see cref="ScannedFile"/> results for the Chronicle service layer to process.
/// </summary>
public sealed class FileScannerPlugin : IFileScannerPlugin
{
    // ── Identity ──────────────────────────────────────────────────────────────

    public string PluginId    => "chronicle.plugin.filescanner";
    public string Name        => "File Scanner";
    public string Version     => System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(FileScannerPlugin).Assembly)?.InformationalVersion.Split('+')[0] ?? "1.3.1";
    public string Author      => "Chronicle";
    public string Description => "Scans local directories for media files. Reads embedded tags (ID3, Vorbis, MP4, MKV) and parses TV episode structure from filenames.";

    // ── Per-media-type thresholds (populated by Configure) ────────────────────

    private readonly Dictionary<string, int> _thresholds = new(StringComparer.OrdinalIgnoreCase);

    public int ConfidenceThreshold => 75;

    public int GetConfidenceThreshold(string mediaTypeName)
    {
        if (_thresholds.TryGetValue(mediaTypeName, out var t)) return t;
        return ConfidenceThreshold;
    }

    // ── Capabilities ──────────────────────────────────────────────────────────

    public MediaTypeSupport[] GetSupportedMediaTypes() =>
    [
        new MediaTypeSupport
        {
            MediaTypeName   = "movies",
            DisplayName     = "Movies",
            HierarchyLevels = 1,
            DefaultPriority = 1,
            SupportedFields = ["title", "overview", "year", "poster_url", "backdrop_url",
                               "runtime_minutes", "genres", "cast", "crew", "rating", "tags"],
        },
        new MediaTypeSupport
        {
            MediaTypeName    = "tv",
            DisplayName      = "TV",
            HierarchyLevels  = 3,
            HierarchyLabels  = ["Show", "Season", "Episode"],
            DefaultPriority  = 1,
            SupportedFields  = ["title", "overview", "year", "poster_url", "backdrop_url",
                                "genres", "cast", "crew", "rating", "tags"],
            LevelFields = new Dictionary<int, List<string>>
            {
                [1] = ["title", "overview", "year", "poster_url", "backdrop_url", "tags"],
                [2] = ["title", "overview", "year", "runtime_minutes", "tags"],
            },
        },
        new MediaTypeSupport
        {
            MediaTypeName    = "music",
            DisplayName      = "Music",
            HierarchyLevels  = 3,
            HierarchyLabels  = ["Artist", "Album", "Track"],
            InteractionVerb  = "listened",
            DefaultPriority  = 1,
            SupportedFields  = ["title", "overview", "poster_url", "genres", "rating", "tags"],
            LevelFields = new Dictionary<int, List<string>>
            {
                [1] = ["title", "overview", "year", "poster_url", "genres", "rating", "tags"],
                [2] = ["title", "year", "runtime_minutes", "tags"],
            },
        },
        // Standalone anime films — flat like "movies", not hierarchical like "anime" (real anime
        // TV series). See Chronicle.Plugin.TMDB's anime_movies declaration for the full rationale.
        new MediaTypeSupport
        {
            MediaTypeName   = "anime_movies",
            DisplayName     = "Anime Movies",
            HierarchyLevels = 1,
            DefaultPriority = 1,
            ProviderFamily  = "movie",
            CastAreActors   = true,
            SupportedFields = ["title", "overview", "year", "poster_url", "backdrop_url",
                               "runtime_minutes", "genres", "cast", "crew", "rating", "tags"],
        },
        new MediaTypeSupport
        {
            MediaTypeName    = "anime",
            DisplayName      = "Anime",
            HierarchyLevels  = 3,
            HierarchyLabels  = ["Show", "Season", "Episode"],
            DefaultPriority  = 1,
            ProviderFamily   = "tv",
            CastAreActors    = true,
            ImportShape      = "episodic",
            Aliases          = ["anime_episode"],
            SupportedFields  = ["title", "overview", "year", "poster_url", "backdrop_url",
                                "genres", "cast", "crew", "rating", "tags"],
            LevelFields = new Dictionary<int, List<string>>
            {
                [1] = ["title", "overview", "year", "poster_url", "backdrop_url", "tags"],
                [2] = ["title", "overview", "year", "runtime_minutes", "tags"],
            },
        },
        new MediaTypeSupport
        {
            MediaTypeName   = "fanedits",
            DisplayName     = "Fan Edits",
            HierarchyLevels = 1,
            DefaultPriority = 1,
            ProviderFamily  = "movie",
            CastAreActors   = true,
            SupportedFields = ["title", "overview", "year", "poster_url", "backdrop_url",
                               "runtime_minutes", "genres", "cast", "crew", "rating", "tags"],
        },
        new MediaTypeSupport
        {
            MediaTypeName   = "audiobooks",
            DisplayName     = "Audiobooks",
            HierarchyLevels = 1,
            InteractionVerb = "listened",
            DefaultPriority = 1,
            ScanStrategy    = "audiobook",
            CastHeading     = "Narrators",
            ImportShape     = "author-series-work",
            SupportedFields = ["title", "overview", "year", "poster_url", "genres", "cast", "rating", "tags"],
        },
    ];

    public PluginSettingsSchema GetSettingsSchema()
    {
        return new PluginSettingsSchema
        {
            Settings = GetSupportedMediaTypes()
                .Select(mt => new SettingDefinition
                {
                    Key          = $"confidence_threshold_{mt.MediaTypeName}",
                    Label        = $"Confidence threshold — {FriendlyName(mt.MediaTypeName)} (0–100)",
                    Description  = ConfidenceDescription(mt.MediaTypeName),
                    Type         = SettingType.Number,
                    Required     = false,
                    DefaultValue = "75",
                })
                .Concat(
                [
                    new SettingDefinition
                    {
                        Key = ExtraVideoKey, Label = "Extra video file types", Type = SettingType.Text, Required = false,
                        Description = "File types to treat as video in addition to the built-in ones, comma separated (for example: rmvb, vob).",
                    },
                    new SettingDefinition
                    {
                        Key = ExtraAudioKey, Label = "Extra audio file types", Type = SettingType.Text, Required = false,
                        Description = "File types to treat as audio in addition to the built-in ones, comma separated (for example: dsf, dff).",
                    },
                ])
                .ToList(),
        };
    }

    private static string FriendlyName(string name) => name switch
    {
        "movies" => "Movies",
        "tv"     => "TV Shows",
        "music"  => "Music",
        _        => System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(name),
    };

    private static string ConfidenceDescription(string mediaTypeName)
    {
        const string header =
            "Minimum confidence score (0–100) for a group to be auto-imported by the " +
            "scheduled scan. Groups below this score appear on the manual Scan page but " +
            "are skipped by background tasks.\n\n";

        return mediaTypeName switch
        {
            "movies" =>
                header +
                "How scores are assigned for Movies:\n" +
                "• 75  — Folder name includes a year, e.g. \"Interstellar (2014)\"\n" +
                "• 55  — Folder name only — no year\n\n" +
                "Recommended: 75 for year-named folders; lower to 55 to import everything.",

            "tv" =>
                header +
                "How scores are assigned for TV Shows (score is for the show root folder):\n" +
                "• Base 55  — Folder name alone, e.g. \"Breaking Bad\"\n" +
                "• +20      — Folder name includes a year, e.g. \"Breaking Bad (2008)\"\n" +
                "• −15      — Audio tag artist name conflicts with folder name\n\n" +
                "Typical results: folder+year = 75, folder only = 55.\n\n" +
                "Recommended: 75 for year-named show folders; 55 to import everything.",

            "music" =>
                header +
                "How scores are assigned for Music (score is per audio file):\n" +
                "• 75  — File has both artist and album tags\n" +
                "• 65  — File has artist or album tag (but not both)\n" +
                "• 50  — File has no useful embedded tags\n\n" +
                "Recommended: 75 imports only well-tagged files; lower to 65 to include " +
                "partially-tagged files; lower to 50 to import everything.",

            "audiobooks" =>
                header +
                "How scores are assigned for Audiobooks (score is per audio file):\n" +
                "• 75  — File has both artist/author and album/title tags\n" +
                "• 65  — File has artist or album tag (but not both)\n" +
                "• 50  — File has no useful embedded tags\n\n" +
                "Recommended: 75 imports only well-tagged files; lower to 65 to include " +
                "partially-tagged files; lower to 50 to import everything.",

            _ =>
                header +
                "How scores are assigned:\n" +
                "• 75  — Folder name includes a year\n" +
                "• 55  — Folder name only\n\n" +
                "Recommended: 75 for year-named folders; 55 to import everything.",
        };
    }

    // ── Lifecycle ─────────────────────────────────────────────────────────────

    private const string ExtraVideoKey = "extra_video_extensions";
    private const string ExtraAudioKey = "extra_audio_extensions";

    public void Configure(IReadOnlyDictionary<string, string> settings)
    {
        FileNameParser.SetExtraExtensions(
            settings.TryGetValue(ExtraVideoKey, out var xv) ? xv : null,
            settings.TryGetValue(ExtraAudioKey, out var xa) ? xa : null);
        _thresholds.Clear();
        foreach (var mt in GetSupportedMediaTypes())
        {
            var key = $"confidence_threshold_{mt.MediaTypeName}";
            if (settings.TryGetValue(key, out var raw)
                && int.TryParse(raw, out var parsed)
                && parsed >= 0 && parsed <= 100)
            {
                _thresholds[mt.MediaTypeName] = parsed;
            }
        }
    }

    // ── Core operation ────────────────────────────────────────────────────────

    /// <summary>
    /// Scans <paramref name="path"/> for video and audio files using parallel I/O so that
    /// network round-trips for tag reads can overlap.
    /// </summary>
    public async Task<List<ScannedFile>> ScanDirectoryAsync(
        string path,
        bool recursive,
        CancellationToken ct = default)
    {
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException($"Scan path does not exist: {path}");

        // A folder that cannot be read (System Volume Information at a drive root, a share with one locked-down folder) is skipped,
        // not allowed to fail the whole scan. Hidden and system files are still included, as before (AttributesToSkip = none).
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible    = true,
            AttributesToSkip      = 0,
        };

        IEnumerable<string> allFiles;
        try
        {
            allFiles = Directory.EnumerateFiles(path, "*", options)
                .Where(f => FileNameParser.IsVideoFile(f) || FileNameParser.IsAudioFile(f))
                .ToList(); // materialise before parallel to avoid lazy-eval cross-thread issues
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new IOException($"Failed to enumerate files in '{path}': {ex.Message}", ex);
        }

        var bag = new ConcurrentBag<ScannedFile>();

        await Parallel.ForEachAsync(allFiles,
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            (file, token) =>
            {
                token.ThrowIfCancellationRequested();

                var isAudio = FileNameParser.IsAudioFile(file);

                // 1. Filename parse
                var scanned = isAudio
                    ? FileNameParser.ParseAudio(file)
                    : FileNameParser.Parse(file);

                // 2. Embedded tag reading — audio only; video tags are not useful and
                //    TagLib opening every MKV/MP4 over a network drive is very slow.
                if (isAudio)
                {
                    var tags = EmbeddedTagReader.Read(file);
                    scanned.AudioArtist          = tags.AudioArtist;
                    scanned.AudioAlbumArtist     = tags.AudioAlbumArtist;
                    scanned.AudioAlbum           = tags.AudioAlbum;
                    scanned.AudioTrackNumber     = tags.AudioTrackNumber ?? scanned.AudioTrackNumber;   // tags win; the file name fills the gap
                    scanned.AudioDiscNumber      = tags.AudioDiscNumber ?? scanned.AudioDiscNumber;
                    scanned.AudioYear            = tags.AudioYear;
                    scanned.AudioGenre           = tags.AudioGenre;
                    scanned.AudioGrouping        = tags.AudioGrouping;
                    scanned.ContainerTitle     ??= tags.ContainerTitle;
                    scanned.ContainerYear      ??= tags.ContainerYear;
                    scanned.ContainerDescription ??= tags.ContainerDesc;
                    scanned.DurationSeconds      = tags.DurationSeconds;
                    scanned.FileSizeBytes        = tags.FileSizeBytes;

                    // Boost confidence from embedded tags: ParseAudio starts at 50 (below the
                    // default 75 threshold). Tags proving the file is well-identified push it over.
                    var hasArtist = !string.IsNullOrWhiteSpace(tags.AudioArtist)
                                 || !string.IsNullOrWhiteSpace(tags.AudioAlbumArtist);
                    var hasAlbum  = !string.IsNullOrWhiteSpace(tags.AudioAlbum);
                    if (hasArtist && hasAlbum)      scanned.ConfidenceScore = 75; // well-tagged
                    else if (hasArtist || hasAlbum) scanned.ConfidenceScore = 65; // partially tagged
                }
                else
                {
                    scanned.FileSizeBytes = GetFileSizeBytes(file);
                }

                // 4. Local poster
                scanned.LocalPosterPath ??= LocalArtFinder.FindPoster(file);

                bag.Add(scanned);
                return ValueTask.CompletedTask;
            });

        return bag.ToList();
    }

    /// <summary>Health check always passes — path validity is checked per-scan.</summary>
    public Task<bool> HealthCheckAsync(CancellationToken ct = default) =>
        Task.FromResult(true);

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static long? GetFileSizeBytes(string filePath)
    {
        try { return new FileInfo(filePath).Length; }
        catch { return null; }
    }
}
