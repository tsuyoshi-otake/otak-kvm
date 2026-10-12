using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.Injection;

namespace OtakKvm.Input.Tests;

public sealed class SoftwareSasTests
{
    [Theory]
    [InlineData(1, true)]   // services
    [InlineData(3, true)]   // services and Ease of Access applications
    [InlineData(0, false)]  // none
    [InlineData(2, false)]  // Ease of Access applications only
    [InlineData(null, false)] // not configured
    public void AllowsServices_FollowsThePolicyValues(int? policy, bool expected)
    {
        SoftwareSas.AllowsServices(policy).ShouldBe(expected);
    }

    [Fact]
    public void IsPermitted_WithoutThePolicy_LogsWhyAndRefuses()
    {
        var log = new DiagnosticLogCapture<SoftwareSasTests>();
        var sent = 0;
        var sas = new SoftwareSas(log, readPolicy: () => null, sendSas: () => sent++);

        sas.IsPermitted().ShouldBeFalse();

        sent.ShouldBe(0);
        var entry = log.WithId(KvmLogEvents.SecureAttentionRequested.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("Result").ShouldBe("PolicyNotSet");
        entry.Prop<int>("PolicyValue").ShouldBe(-1);
    }

    [Fact]
    public void IsPermitted_WithServicesAllowed_LogsNothing()
    {
        var log = new DiagnosticLogCapture<SoftwareSasTests>();
        var sas = new SoftwareSas(log, readPolicy: () => 1, sendSas: () => { });

        sas.IsPermitted().ShouldBeTrue();
        log.Entries.ShouldBeEmpty();
    }

    [Fact]
    public void Send_CallsSendSas_AndLogsIt()
    {
        var log = new DiagnosticLogCapture<SoftwareSasTests>();
        var sent = 0;
        var sas = new SoftwareSas(log, readPolicy: () => 3, sendSas: () => sent++);

        sas.Send().ShouldBeTrue();

        sent.ShouldBe(1);
        var entry = log.WithId(KvmLogEvents.SecureAttentionRequested.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Prop<string>("Result").ShouldBe("Sent");
        entry.Prop<int>("PolicyValue").ShouldBe(3);
    }

    [Fact]
    public void Send_WhenSendSasThrows_ReturnsFalseAndLogsTheFailure()
    {
        var log = new DiagnosticLogCapture<SoftwareSasTests>();
        var sas = new SoftwareSas(log, readPolicy: () => 1, sendSas: () => throw new DllNotFoundException("sas.dll"));

        sas.Send().ShouldBeFalse();

        var entry = log.WithId(KvmLogEvents.SecureAttentionRequested.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("Result").ShouldBe("Failed");
        entry.Exception.ShouldBeOfType<DllNotFoundException>();
    }

    [Fact]
    public void AnUnreadablePolicy_CountsAsNotSet()
    {
        var log = new DiagnosticLogCapture<SoftwareSasTests>();
        var sas = new SoftwareSas(log, readPolicy: () => throw new UnauthorizedAccessException(), sendSas: () => { });

        sas.IsPermitted().ShouldBeFalse();
        log.WithId(KvmLogEvents.SecureAttentionRequested.Id).ShouldHaveSingleItem().Prop<int>("PolicyValue").ShouldBe(-1);
    }
}
