using Elio.Core;

namespace Elio.Tests;

public sealed class SessionTransferTests
{
    [Theory]
    [InlineData(SessionFormat.MyXterm)]
    [InlineData(SessionFormat.MobaXterm)]
    [InlineData(SessionFormat.Putty)]
    public void DirectSessionsRoundTripWithoutSecrets(SessionFormat format)
    {
        var group = new HostGroup { Name = "Ops", Port = 2222 };
        var child = new HostGroup { Name = "API", ParentId = group.Id };
        var library = new HostLibrary
        {
            Groups = [group, child],
            Hosts = [
                new() { Name = "DB #1", Address = "db.example", User = "dev", Port = 0, GroupId = child.Id, KeyPath = "secret.pem" },
                new() { Address = "hidden", JumpHosts = [Guid.NewGuid()] },
                new() { Address = "hidden", Kind = HostKind.Telnet },
                new() { Address = "bad\nhost" }
            ]
        };
        var export = HostImport.ExportSessions(library, format);
        Assert.Equal(1, export.Count);
        string text = HostImport.TextOf(export.Data);
        Assert.DoesNotContain("secret", text);
        Assert.DoesNotContain("hidden", text);
        var imported = format switch
        {
            SessionFormat.MyXterm => HostImport.FromMyXterm(text),
            SessionFormat.Putty => HostImport.FromPuttyFile(text),
            _ => HostImport.FromMobaXterm(text)
        };
        var host = Assert.Single(imported.Hosts);
        Assert.Equal("DB #1", host.Name);
        Assert.Equal("dev", host.User);
        Assert.Equal("db.example", host.Address);
        Assert.Equal(2222, host.Port);
        if (format != SessionFormat.Putty)
        {
            Assert.Equal(["Ops", "API"], imported.Groups.Select(g => g.Name));
            Assert.Equal(imported.Groups[1].Id, host.GroupId);
        }
    }

    [Fact]
    public void PreviewRespectsLocalRenamesButDistinguishesUsersAndPorts()
    {
        var library = new HostLibrary { Hosts = [new() { Name = "renamed", Address = "db", User = "ops" }] };
        var incoming = new HostLibrary { Hosts = [
            new() { Name = "original", Address = "db", User = "ops" },
            new() { Name = "other", Address = "db", User = "dev" },
            new() { Name = "port", Address = "db", User = "ops", Port = 2222 },
            new() { Name = "duplicate", Address = "db", User = "dev" }
        ] };
        var rows = HostImport.PreviewSessions(library, incoming);
        Assert.Equal(["renamed", null, null, "other"], rows.Select(r => r.Existing));
        Assert.Single(library.Hosts);
        Assert.Equal(4, incoming.Hosts.Count);
    }

    [Fact]
    public void ReadsMyXtermDefaultsAndSkipsIndirectAndNonSshSessions()
    {
        var library = HostImport.FromMyXterm("""
            version = 1
            [[session]]
            id = "s-1"
            name = "web"
            host = "web.example"
            identity_file = "external.key"
            [[session]]
            host = "desktop"
            kind = "rdp"
            [[session]]
            host = "internal"
            jump = "jump"
            [[session]]
            host = "proxied"
            [session.ssh]
            proxy_command = ["tool"]
            """);
        var host = Assert.Single(library.Hosts);
        Assert.Null(host.KeyPath);
        Assert.Equal(22, host.Port);
        Assert.Throws<ImportFormatException>(() => HostImport.FromMyXterm("[[session"));
    }

    [Fact]
    public void ReadsOnlySshSessionValuesFromRegistryText()
    {
        var library = HostImport.FromPuttyFile("""
            Windows Registry Editor Version 5.00
            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\Dev%20box]
            "Protocol"="ssh"
            "HostName"="dev"
            "PortNumber"=dword:000008ae
            "PublicKeyFile"="test.ppk"
            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\other]
            "Protocol"="telnet"
            "HostName"="other"
            """);
        var host = Assert.Single(library.Hosts);
        Assert.Equal("Dev box", host.Name);
        Assert.Equal(2222, host.Port);
        Assert.Null(host.KeyPath);
    }
}
