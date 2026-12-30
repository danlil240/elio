using Elio.Core;

namespace Elio.Tests;

public sealed class HostImportTabbyTests
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // As Tabby writes it: block lists, a key in brackets or in a block, and much the import never looks at.
    private const string Config = """
        version: 8
        profiles:
          - type: ssh
            name: 'db: primary'
            icon: fas fa-desktop
            group: g2
            options:
              host: db.example.com
              port: 2222
              user: postgres
              privateKeys:
                - vault://0f1e2d
                - file://~/.ssh/db
              jumpHost: ssh:custom:edge
              forwardedPorts:
                - {type: Local, host: 127.0.0.1, port: 8080, targetAddress: localhost, targetPort: 80}
              scripts:
                - expect: '$ '
                  send: |-
                    echo one
                      - host: not-a-profile
          - type: ssh
            id: ssh:custom:edge
            name: edge
            options:
              host: edge.example.com
              jumpHost: ssh:custom:outer
              algorithms: {kex: [curve25519-sha256], cipher: []}
          - type: ssh
            id: ssh:custom:outer
            name: outer
            group: Old name
            options:
              host: outer.example.com
              user: "o\u0075ter"
          - type: telnet
            name: switch
            options:
              host: switch.example.com
          - type: local
            name: shell
            options:
              command: pwsh.exe
        groups:
          - id: g1
            name: Production
            defaults:
              ssh:
                options:
                  port: 9
          - id: g2
            name: Database
            parentGroupId: g1
        profileDefaults:
          ssh:
            options:
              user: admin
        ssh:
          warnOnClose: true
        """;

    [Fact]
    public void ProfilesArriveWithTheirGroupsDefaultsAndJumpHosts()
    {
        HostLibrary library = HostImport.FromTabby(Config.Replace("\n", "\r\n"));
        HostEntry Named(string name) => library.Hosts.Single(host => host.Name == name);

        Assert.Equal(["db: primary", "edge", "outer", "switch"], library.Hosts.Select(host => host.Name));
        HostEntry db = Named("db: primary");
        Assert.Equal("db.example.com", db.Address);
        Assert.Equal(2222, db.Port);
        Assert.Equal("postgres", db.User);
        Assert.Equal(Home + "/.ssh/db", db.KeyPath);
        Assert.Empty(db.Forwards);
        // Each names only the one before it, as Elio goes on from there by itself.
        Assert.Equal([Named("edge").Id], db.JumpHosts);
        Assert.Equal([Named("outer").Id], Named("edge").JumpHosts);
        Assert.Empty(Named("outer").JumpHosts);
        Assert.Equal("admin", Named("edge").User);
        Assert.Equal("outer", Named("outer").User);
        Assert.Equal(23, Named("switch").Port);

        HostGroup database = library.Groups.Single(group => group.Id == db.GroupId);
        Assert.Equal("Database", database.Name);
        Assert.Equal("Production", library.Groups.Single(group => group.Id == database.ParentId).Name);
        Assert.Equal("Old name", library.Groups.Single(group => group.Id == Named("outer").GroupId).Name);
    }

    [Fact]
    public void AProfileThatSaysNoUserIsRootAsInTabby()
    {
        HostLibrary library = HostImport.FromTabby("profiles:\n- type: ssh\n  name: a\n  options:\n    host: a.example.com\n");

        Assert.Equal("root", library.Hosts.Single().User);
    }

    [Fact]
    public void AnEncryptedSettingsFileSaysWhatToDo()
    {
        var error = Assert.Throws<ImportFormatException>(() => HostImport.FromTabby("vault:\n  version: 1\n  contents: AAAA\nencrypted: true\n"));

        Assert.Contains("Tabby", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("version: 8\n")]
    [InlineData("profiles: [")]
    public void WhatIsNotATabbyFileIsRefused(string text) =>
        Assert.Throws<ImportFormatException>(() => HostImport.FromTabby(text));
}
