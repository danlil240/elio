using Elio.Core;

namespace Elio.Tests;

public sealed class HostImportWindTermTests
{
    private const string Secret = "oz1SBNNX05bRhmaAgWwDCNSv";

    private static string Sessions(string key) => $$"""
        [
          {
            "session.autoLogin" : "{{Secret}}",
            "session.group" : "Production>Edge",
            "session.label" : "Edge one",
            "session.port" : 2222,
            "session.protocol" : "SSH",
            "session.target" : "deploy@192.0.2.10",
            "session.uuid" : "28d6bfe4-145a-4170-985d-5e721ac601ee",
            "ssh.identityFilePath" : "{{key}}"
          },
          { "session.label" : "Switch", "session.protocol" : "Telnet", "session.target" : "switch.example.com" },
          { "session.label" : "Bash", "session.protocol" : "Shell", "session.target" : "D:/Git/bin/bash.exe" }
        ]
        """;

    [Fact]
    public void WindTermSessionsArriveWithTheirGroupsAndWithoutSecrets()
    {
        HostLibrary library = HostImport.FromWindTerm(Sessions("$(HomeDir)/.ssh/id_ed25519"));

        Assert.Equal(2, library.Hosts.Count);
        HostEntry ssh = library.Hosts[0];
        Assert.Equal("Edge one", ssh.Name);
        Assert.Equal("192.0.2.10", ssh.Address);
        Assert.Equal("deploy", ssh.User);
        Assert.Equal(2222, ssh.Port);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "/.ssh/id_ed25519", ssh.KeyPath);
        HostGroup edge = library.Groups.Single(group => group.Id == ssh.GroupId);
        Assert.Equal("Edge", edge.Name);
        Assert.Equal("Production", library.Groups.Single(group => group.Id == edge.ParentId).Name);

        HostEntry telnet = library.Hosts[1];
        Assert.Equal(HostKind.Telnet, telnet.Kind);
        Assert.Equal(23, telnet.Port);
        Assert.DoesNotContain(Secret, System.Text.Json.JsonSerializer.Serialize(library.Hosts));
    }

    // As WindTerm 2.7.0 writes them: the jump servers by id, numbered in the order they are passed.
    [Fact]
    public void WindTermJumpServersComeAlong()
    {
        static string Session(string label, string jumps) =>
            $$"""{ "session.label": "{{label}}", "session.protocol": "SSH", "session.target": "{{label}}.example.com", "session.uuid": "id-{{label}}"{{jumps}} }""";

        const string ByBastion = """, "session.proxy": "JumpServers", "session.proxyJumpServer1": "id-bastion,bastion" """;
        HostLibrary library = HostImport.FromWindTerm("[" + string.Join(",",
            Session("chain", ByBastion + """, "session.proxyJumpServer2": "id-web,Production / web" """),
            Session("web", ByBastion),
            Session("bastion", string.Empty),
            Session("gone", """, "session.proxy": "JumpServers", "session.proxyJumpServer1": "id-nobody,nobody" """),
            Session("unused", """, "session.proxyJumpServer1": "id-bastion,bastion" """)) + "]");
        HostEntry Named(string name) => library.Hosts.Single(host => host.Name == name);

        // Elio goes on from the web server to the bastion by itself, so the chain names only the web server.
        Assert.Equal([Named("web").Id], Named("chain").JumpHosts);
        Assert.Equal([Named("bastion").Id], Named("web").JumpHosts);
        Assert.Empty(Named("gone").JumpHosts);
        Assert.Empty(Named("unused").JumpHosts);
    }

    [Fact]
    public void AWindTermKeyNamedFromAnUnknownFolderIsLeftOut()
    {
        Assert.Null(HostImport.FromWindTerm(Sessions("keys/id_rsa")).Hosts[0].KeyPath);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("[]")]
    public void WhatIsNotAWindTermFileIsRefused(string text) =>
        Assert.Throws<ImportFormatException>(() => HostImport.FromWindTerm(text));
}
