using System;
using System.IO;
using Emily.Services.Changes;

namespace Emily.Tests;

public sealed class ChangeProposalTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "emily_test_" + Guid.NewGuid().ToString("N"));

    public ChangeProposalTests()
    {
        Directory.CreateDirectory(_temp);
    }

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); } catch { }
    }

    [Fact]
    public void Apply_and_revert_restore_original_content()
    {
        var projectRoot = Path.Combine(_temp, "project");
        Directory.CreateDirectory(projectRoot);
        var file = Path.Combine(projectRoot, "app.php");
        File.WriteAllText(file, "<?php echo 1;\n");

        var service = new JsonChangeProposalService(Path.Combine(_temp, "data"));
        var proposal = service.Propose("proj", projectRoot, "app.php", "<?php echo 2;\n", "cambio", "ses");

        service.Apply("proj", projectRoot, proposal.Id, "ses");
        Assert.Equal("<?php echo 2;\n", File.ReadAllText(file));

        service.Revert("proj", projectRoot, proposal.Id, "ses");
        Assert.Equal("<?php echo 1;\n", File.ReadAllText(file));
    }

    [Fact]
    public void Revert_of_new_file_deletes_it()
    {
        var projectRoot = Path.Combine(_temp, "project2");
        Directory.CreateDirectory(projectRoot);

        var service = new JsonChangeProposalService(Path.Combine(_temp, "data2"));
        var proposal = service.Propose("proj2", projectRoot, "nuevo.txt", "hola", "nuevo", "ses");

        service.Apply("proj2", projectRoot, proposal.Id, "ses");
        Assert.True(File.Exists(Path.Combine(projectRoot, "nuevo.txt")));

        service.Revert("proj2", projectRoot, proposal.Id, "ses");
        Assert.False(File.Exists(Path.Combine(projectRoot, "nuevo.txt")));
    }
}
