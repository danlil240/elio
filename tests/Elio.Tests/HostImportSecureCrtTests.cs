using System.Text;
using Elio.Core;

namespace Elio.Tests;

public sealed class HostImportSecureCrtTests
{
    private const string Password = "03:SecureCrtEncryptedPassword";

    private static ImportFile File(string path, params string[] lines) => new(path, Encoding.UTF8.GetBytes(string.Join("\r\n", lines)));

    private static void AssertSessions(HostLibrary library)
    {
        HostEntry Named(string name) => library.Hosts.Single(host => host.Name == name);

        HostEntry web = Named("web");
        Assert.Equal(2222, web.Port);
        Assert.Equal("deploy", web.User);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh") + "/id_ed25519", web.KeyPath);
        Assert.Equal([Named("jump").Id], web.JumpHosts);
        Assert.Equal("Prod", library.Groups.Single(group => group.Id == web.GroupId).Name);
        Assert.Equal(2, library.Hosts.Count);
        Assert.DoesNotContain(Password, System.Text.Json.JsonSerializer.Serialize(library.Hosts));
    }

    [Fact]
    public void ASessionsFolderArrivesWithItsFoldersAndJumpHosts() => AssertSessions(HostImport.FromSecureCrt(
    [
        File("Config/Sessions/Prod/web.ini",
            "S:\"Protocol Name\"=SSH2",
            "S:\"Hostname\"=web.example.com",
            "S:\"Username\"=deploy",
            "D:\"[SSH2] Port\"=000008ae",
            "D:\"Port\"=00000017",
            $"S:\"Password V2\"={Password}",
            "S:\"Identity Filename V2\"=${VDS_SSH_DATA_PATH}/id_ed25519.pub::rawkey",
            "S:\"Firewall Name\"=Session:Prod\\jump",
            "Z:\"Description\"=00000001",
            " S:\"Hostname\"=not.this.one"),
        File("Config/Sessions/Prod/jump.ini", "S:\"Protocol Name\"=SSH2", "S:\"Hostname\"=jump.example.com"),
        File("Config/Sessions/Prod/__FolderData__.ini", "S:\"Folder List\"="),
        File("Config/Sessions/Default.ini", "S:\"Protocol Name\"=SSH2", "S:\"Hostname\"=default.example.com"),
        File("Config/SSH2.ini", "S:\"Identity Filename V2\"="),
    ]));

    [Fact]
    public void AnXmlExportArrivesTheSameWay() => AssertSessions(HostImport.FromSecureCrtXml($"""
        <?xml version="1.0" encoding="UTF-8"?>
        <VanDyke version="3.0">
          <key name="Sessions">
            <key name="Default"><string name="Protocol Name">SSH2</string><string name="Hostname">default</string></key>
            <key name="Prod">
              <key name="web">
                <dword name="Is Session">1</dword>
                <string name="Protocol Name">SSH2</string>
                <string name="Hostname">web.example.com</string>
                <dword name="[SSH2] Port">2222</dword>
                <string name="Username">deploy</string>
                <string name="Password V2">{Password}</string>
                <string name="Identity Filename V2">{"${VDS_SSH_DATA_PATH}"}/id_ed25519</string>
                <string name="Firewall Name">Session:prod/jump</string>
              </key>
              <key name="jump">
                <string name="Protocol Name">SSH2</string>
                <string name="Hostname">jump.example.com</string>
              </key>
            </key>
          </key>
        </VanDyke>
        """));

    [Theory]
    [InlineData("nope")]
    [InlineData("<VanDyke/>")]
    [InlineData("<!DOCTYPE x []><VanDyke><key name=\"Sessions\"/></VanDyke>")]
    public void WhatIsNotAnExportIsRefused(string xml) => Assert.Throws<ImportFormatException>(() => HostImport.FromSecureCrtXml(xml));
}
