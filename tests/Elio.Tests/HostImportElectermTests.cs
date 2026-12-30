using Elio.Core;

namespace Elio.Tests;

public sealed class HostImportElectermTests
{
    private const string Password = "ElectermPlainPassword";
    private const string KeyText = "-----BEGIN OPENSSH PRIVATE KEY-----ElectermKeyBody";

    private const string Export = $$"""
        {
          "bookmarkGroups": [
            { "id": "default", "title": "default", "bookmarkIds": ["t1"], "bookmarkGroupIds": [] },
            { "id": "g1", "title": "Production", "bookmarkIds": [], "bookmarkGroupIds": ["g2"] },
            { "id": "g2", "title": "Database", "bookmarkIds": ["s1", "s2"], "bookmarkGroupIds": ["g1"] }
          ],
          "bookmarks": [
            { "id": "s1", "title": "db", "host": "db.example.com", "port": 2222, "username": "postgres", "password": "{{Password}}",
              "privateKey": "{{KeyText}}", "privateKeyPath": "~/.ssh/db", "connectionHoppings": [ { "host": "bastion", "username": "jump", "password": "{{Password}}" } ] },
            { "id": "s2", "type": "ssh", "title": "db2", "host": "db2.example.com", "connectionHoppings": [ { "host": "bastion", "username": "jump" } ] },
            { "id": "t1", "type": "telnet", "title": "switch", "host": "switch.example.com" },
            { "id": "r1", "type": "rdp", "title": "office", "host": "office", "username": "me", "domain": "CORP" },
            { "id": "f1", "type": "ftp", "title": "web", "host": "ftp.example.com", "user": "web", "secure": true },
            { "id": "l1", "type": "local", "title": "shell" }
          ]
        }
        """;

    [Fact]
    public void BookmarksArriveWithTheirGroupsAndJumpHostsAndWithoutSecrets()
    {
        HostLibrary library = HostImport.FromElecterm(Export);
        HostEntry Named(string name) => library.Hosts.Single(host => host.Name == name);

        HostEntry db = Named("db");
        Assert.Equal(2222, db.Port);
        Assert.Equal("postgres", db.User);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "/.ssh/db", db.KeyPath);

        // Both go through the same bastion, which is there once.
        HostEntry bastion = Named("jump@bastion");
        Assert.Equal([bastion.Id], db.JumpHosts);
        Assert.Equal([bastion.Id], Named("db2").JumpHosts);

        // The groups here name each other, which must not go round for ever.
        Assert.Equal("Database", library.Groups.Single(group => group.Id == db.GroupId).Name);
        Assert.Null(Named("switch").GroupId);
        Assert.Equal(HostKind.Telnet, Named("switch").Kind);
        Assert.Equal("CORP\\me", Named("office").User);
        Assert.Equal(HostKind.Ftp, Named("web").Kind);
        Assert.Equal("web", Named("web").User);
        Assert.Equal(6, library.Hosts.Count);

        string saved = System.Text.Json.JsonSerializer.Serialize(library.Hosts);
        Assert.DoesNotContain(Password, saved);
        Assert.DoesNotContain("ElectermKeyBody", saved);
    }

    [Fact]
    public void AnAlreadySavedJumpHostStaysTheOneThatIsJumpedThrough()
    {
        var here = new HostLibrary { Hosts = [new HostEntry { Name = "my bastion", Address = "bastion", Port = 22, User = "jump" }] };
        HostLibrary found = HostImport.FromElecterm(Export);

        var rows = HostImport.PreviewSessions(here, found);
        found.Hosts = HostImport.NewSessions(rows);
        LibraryMerge.Merge(here, found, _ => false);

        HostEntry db = here.Hosts.Single(host => host.Name == "db");
        Assert.Equal([here.Hosts[0].Id], db.JumpHosts);
        Assert.Single(here.Hosts, host => host.Address == "bastion");
    }

    // As Electerm writes them: a hop picked from the bookmarks carries a copy of that one's login.
    [Fact]
    public void AHopThatIsABookmarkIsJumpedThroughAsThatOne()
    {
        const string Bastion = """{ "host": "bastion", "port": 22, "username": "jump", "bookmarkId": "b" }""";
        const string Web = """{ "host": "web", "port": 2222, "username": "deploy", "bookmarkId": "w" }""";
        HostLibrary library = HostImport.FromElecterm($$"""
            { "bookmarks": [
              { "id": "d", "title": "db", "host": "db", "connectionHoppings": [ {{Bastion}}, {{Web}} ] },
              { "id": "w", "title": "web", "host": "web", "port": 2222, "username": "deploy", "connectionHoppings": [ {{Bastion}} ] },
              { "id": "b", "title": "bastion", "host": "bastion", "port": 22, "username": "jump" },
              { "id": "o", "title": "other", "host": "other", "connectionHoppings": [ {{Web}} ] }
            ] }
            """);
        HostEntry Named(string name) => library.Hosts.Single(host => host.Name == name);

        Assert.Equal([Named("web").Id], Named("db").JumpHosts);
        Assert.Equal([Named("bastion").Id], Named("web").JumpHosts);

        // "other" goes to the web server directly, not by way of the bastion, so it gets one that does that.
        Assert.Equal([Named("deploy@web:2222").Id], Named("other").JumpHosts);
        Assert.Empty(Named("deploy@web:2222").JumpHosts);
        Assert.Equal(5, library.Hosts.Count);
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("{}")]
    [InlineData("""{"bookmarks":[]}""")]
    public void WhatIsNotAnElectermExportIsRefused(string text) =>
        Assert.Throws<ImportFormatException>(() => HostImport.FromElecterm(text));
}
