using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Service.Tests;

public sealed class MatrixStoreDiagnosticsTests : IDisposable
{
    private readonly string _root;
    private readonly string _path;

    public MatrixStoreDiagnosticsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "otak-kvm-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _path = Path.Combine(_root, "matrix.json");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // best-effort cleanup
        }
    }

    [Fact]
    public void CorruptMatrixFile_StartsEmpty_KeepsACopy_AndLogsAWarningWithBothPaths()
    {
        File.WriteAllText(_path, "{ this is not json");
        var log = new DiagnosticLogCapture<MatrixStore>();

        var store = new MatrixStore(_path, log);

        store.Current.Slots.ShouldBeEmpty();
        var warning = log.WithId(KvmLogEvents.MatrixFailed.Id).ShouldHaveSingleItem();
        warning.Level.ShouldBe(LogLevel.Warning);
        warning.Prop<string>("Path").ShouldBe(_path);
        warning.Prop<string>("Operation").ShouldBe("Read");
        File.ReadAllText(warning.Prop<string>("Backup")).ShouldBe("{ this is not json");
        warning.Exception.ShouldNotBeNull();
    }

    [Fact]
    public void MissingMatrixFile_IsNotAnError()
    {
        var log = new DiagnosticLogCapture<MatrixStore>();

        var store = new MatrixStore(_path, log);

        store.Current.Slots.ShouldBeEmpty();
        log.Entries.ShouldBeEmpty();
    }

    [Fact]
    public void CorruptMatrixFile_WithoutALogger_StillStartsEmpty()
    {
        File.WriteAllText(_path, "[[[");

        new MatrixStore(_path).Current.Slots.ShouldBeEmpty();
    }
}
