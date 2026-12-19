using System;
using System.IO;
using Emily.Models;
using Emily.Services.Projects;
using Emily.Services.Security;
using Emily.Services.Storage;

namespace Emily.Tests;

public sealed class SecurityAndMetricsTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "emily_sec_" + Guid.NewGuid().ToString("N"));

    public SecurityAndMetricsTests()
    {
        Directory.CreateDirectory(_temp);
    }

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); } catch { }
    }

    private Project CreateProject(string root) => new()
    {
        Id = "proj_" + Path.GetFileName(root),
        Name = "Demo",
        Path = root
    };

    [Fact]
    public void Scanner_detects_controller_action_without_authorization()
    {
        var root = Path.Combine(_temp, "app1");
        Directory.CreateDirectory(Path.Combine(root, "app", "Http", "Controllers"));
        File.WriteAllText(
            Path.Combine(root, "app", "Http", "Controllers", "OrderController.php"),
            """
            <?php
            namespace App\Http\Controllers;

            class OrderController
            {
                public function destroy(Order $order)
                {
                    $order->delete();
                    return back();
                }
            }
            """);

        var scanner = new SecurityScanner(new JsonProjectStateStore(Path.Combine(_temp, "data1")));
        var findings = scanner.Scan(CreateProject(root));

        Assert.Contains(findings, f => f.Title.Contains("IDOR", StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_does_not_flag_action_with_authorize()
    {
        var root = Path.Combine(_temp, "app2");
        Directory.CreateDirectory(Path.Combine(root, "app", "Http", "Controllers"));
        File.WriteAllText(
            Path.Combine(root, "app", "Http", "Controllers", "OrderController.php"),
            """
            <?php
            namespace App\Http\Controllers;

            class OrderController
            {
                public function destroy(Order $order)
                {
                    $this->authorize('delete', $order);
                    $order->delete();
                    return back();
                }
            }
            """);

        var scanner = new SecurityScanner(new JsonProjectStateStore(Path.Combine(_temp, "data2")));
        var findings = scanner.Scan(CreateProject(root));

        Assert.DoesNotContain(findings, f => f.Title.Contains("IDOR", StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_detects_secret_in_dotenv_and_scan_files_replaces_cached_findings()
    {
        var root = Path.Combine(_temp, "app3");
        Directory.CreateDirectory(root);
        var envPath = Path.Combine(root, ".env");
        File.WriteAllText(envPath, "APP_ENV=local\nDB_PASSWORD=SuperSecretoReal123456\n");

        var scanner = new SecurityScanner(new JsonProjectStateStore(Path.Combine(_temp, "data3")));
        var project = CreateProject(root);

        var first = scanner.Scan(project);
        Assert.Contains(first, f => f.Location.StartsWith(".env", StringComparison.Ordinal));

        File.WriteAllText(envPath, "APP_ENV=local\nDB_PASSWORD=\n");
        var second = scanner.ScanFiles(project, [".env"]);

        Assert.DoesNotContain(second, f => f.Location.StartsWith(".env", StringComparison.Ordinal));
    }

    [Fact]
    public void Project_metrics_reports_php_methods_and_duplication()
    {
        var root = Path.Combine(_temp, "app4");
        Directory.CreateDirectory(Path.Combine(root, "app", "Services"));
        var body = """
            public function calcular($a, $b)
            {
                $total = 0;
                if ($a > 0) {
                    $total += $a;
                }
                if ($b > 0) {
                    $total += $b;
                }
                foreach ([1, 2, 3] as $n) {
                    $total += $n;
                }
                return $total;
            }
            """;
        File.WriteAllText(Path.Combine(root, "app", "Services", "A.php"), "<?php\nclass A {\n" + body + "\n}\n");
        File.WriteAllText(Path.Combine(root, "app", "Services", "B.php"), "<?php\nclass B {\n" + body + "\n}\n");

        var metrics = ProjectMetrics.Build(root);

        Assert.Contains("Métricas del proyecto", metrics);
        Assert.Contains("Funciones/métodos PHP: 2", metrics);
        Assert.Contains("Duplicación: 1 grupos", metrics);
    }
}
