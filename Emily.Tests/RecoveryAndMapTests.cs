using System;
using System.IO;
using Emily.Services.Projects;
using Emily.Services.Storage;

namespace Emily.Tests;

public sealed class RecoveryAndMapTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "emily_recovery_" + Guid.NewGuid().ToString("N"));

    public RecoveryAndMapTests()
    {
        Directory.CreateDirectory(_temp);
    }

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); } catch { }
    }

    [Fact]
    public void RepairProject_rebuilds_missing_cache_and_cleans_corrupt_journal_lines()
    {
        var store = new JsonSessionStore(Path.Combine(_temp, "data"));
        var journalDir = Path.Combine(_temp, "data", "projects", "p1", "journal");
        Directory.CreateDirectory(journalDir);
        var journalPath = Path.Combine(journalDir, "ses_001.jsonl");
        var validUser = "{\"role\":\"User\",\"text\":\"Arregla el login\",\"createdAt\":\"2026-01-01T10:00:00+00:00\",\"toolCalls\":[]}";
        var validAssistant = "{\"role\":\"Assistant\",\"text\":\"Hecho\",\"createdAt\":\"2026-01-01T10:01:00+00:00\",\"toolCalls\":[]}";
        File.WriteAllText(journalPath, validUser + "\n{linea rota\n" + validAssistant + "\n");

        var report = store.RepairProject("p1");
        var cache = store.LoadProject("p1");

        Assert.True(report.WasRepaired);
        Assert.Equal(1, report.RemovedJournalLines);
        Assert.Contains("ses_001", report.RecoveredSessionIds);
        Assert.Contains("ses_001", report.CorruptedSessionIds);
        Assert.NotNull(cache);
        var session = Assert.Single(cache!.Sessions);
        Assert.Equal("ses_001", session.Id);
        Assert.Equal("Arregla el login", session.Title);
        Assert.Equal(2, session.MessageCount);
        Assert.True(session.IsCorrupted);
        Assert.True(File.Exists(journalPath + ".corrupt.bak"));
        Assert.DoesNotContain("{linea rota", File.ReadAllText(journalPath));
        Assert.Equal(2, store.LoadMessages("p1", "ses_001").Count);
    }

    [Fact]
    public void RepairProject_uses_backup_and_does_not_overwrite_it_with_corrupt_main()
    {
        var store = new JsonSessionStore(Path.Combine(_temp, "data"));
        var projectDir = Path.Combine(_temp, "data", "projects", "p2");
        var journalDir = Path.Combine(projectDir, "journal");
        Directory.CreateDirectory(journalDir);
        File.WriteAllText(Path.Combine(journalDir, "ses_002.jsonl"),
            "{\"role\":\"User\",\"text\":\"hola\",\"createdAt\":\"2026-01-01T10:00:00+00:00\",\"toolCalls\":[]}\n");

        var original = new SessionCacheFile
        {
            ProjectId = "p2",
            Sessions = { new CachedSession { Id = "ses_002", Title = "Sesión original", MessageCount = 1 } }
        };
        store.SaveProject(original);
        var mainPath = Path.Combine(projectDir, "sessions.cache.json");
        var backupPath = Path.Combine(projectDir, "sessions.cache.bak.json");
        var backupBefore = File.ReadAllText(backupPath);
        File.WriteAllText(mainPath, "{corrupto");

        var report = store.RepairProject("p2");
        var cache = store.LoadProject("p2");

        Assert.True(report.CacheWasCorrupt);
        Assert.True(report.BackupUsed);
        Assert.NotNull(cache);
        var session = Assert.Single(cache!.Sessions);
        Assert.Equal("Sesión original", session.Title);
        Assert.NotEqual("{corrupto", File.ReadAllText(mainPath));
        Assert.Contains("\"projectId\": \"p2\"", File.ReadAllText(backupPath));
        Assert.NotEqual("{corrupto", backupBefore);
    }

    [Fact]
    public void ProjectMap_includes_version_rules_relations_routes_and_controller_actions()
    {
        var root = Path.Combine(_temp, "laravel");
        Directory.CreateDirectory(Path.Combine(root, "app", "Models"));
        Directory.CreateDirectory(Path.Combine(root, "app", "Http", "Controllers"));
        Directory.CreateDirectory(Path.Combine(root, "routes"));
        File.WriteAllText(Path.Combine(root, "composer.json"),
            "{\"require\":{\"php\":\"^8.2\",\"laravel/framework\":\"^11.0\"}}");
        File.WriteAllText(Path.Combine(root, "app", "Models", "User.php"),
            "<?php class User extends Model { public function posts() { return $this->hasMany(Post::class); } public function roles() { return $this->belongsToMany(Role::class); } }");
        File.WriteAllText(Path.Combine(root, "app", "Http", "Controllers", "UserController.php"),
            "<?php class UserController { public function index() {} public function store() {} private function helper() {} }");
        File.WriteAllText(Path.Combine(root, "routes", "web.php"),
            "<?php Route::get('/users', [UserController::class, 'index']); Route::resource('posts', PostController::class);");

        var map = ProjectMap.Build(root);

        Assert.Contains("Reglas por versión de Laravel (detectada: ^11.0)", map);
        Assert.Contains("bootstrap/app.php", map);
        Assert.Contains("User: hasMany Post, belongsToMany Role", map);
        Assert.Contains("GET /users → UserController@index", map);
        Assert.Contains("RESOURCE /posts → PostController", map);
        Assert.Contains("UserController: index, store", map);
        Assert.DoesNotContain("helper", map);
    }
}
