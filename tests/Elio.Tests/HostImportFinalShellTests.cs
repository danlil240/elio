using System.Text;
using Elio.Core;

namespace Elio.Tests;

public sealed class HostImportFinalShellTests
{
    private const string Password = "kR8uFinalShellSecretBlob==";

    private static ImportFile File(string path, string json) => new(path, Encoding.UTF8.GetBytes(json));

    private static string Connection(string name, string parent, string type = "100", string deleted = "0") => $$"""
        {"id":"{{name}}","name":"{{name}}","host":"{{name}}.example.com","port":2200,"user_name":"root",
         "conection_type":{{type}},"authentication_type":2,"secret_key_id":"k1","password":"{{Password}}",
         "parent_id":"{{parent}}","proxy_id":"0","delete_time":{{deleted}}}
        """;

    [Fact]
    public void FinalShellConnectionsArriveInTheirFolders()
    {
        HostLibrary library = HostImport.FromFinalShell(
        [
            File("conn/a/folder.json", """{"id":"a","name":"Production","parent_id":"root","delete_time":0}"""),
            File("conn/a/b/folder.json", """{"id":"b","name":"Database","parent_id":"a","delete_time":0}"""),
            File("conn/a/b/db_connect_config.json", Connection("db", "b")),
            File("conn/win_connect_config.json", Connection("win", "root", type: "101")),
            File("conn/old_connect_config.json", Connection("old", "root", deleted: "1700000000000")),
            File("conn/broken_connect_config.json", "{"),
            File("config.json", """{"secret_key_list":[{"id":"k1","key_data":"c2VjcmV0"}]}"""),
        ]);

        Assert.Equal(["db", "win"], library.Hosts.Select(host => host.Name).Order());
        HostEntry database = library.Hosts.Single(host => host.Name == "db");
        Assert.Equal("db.example.com", database.Address);
        Assert.Equal(2200, database.Port);
        Assert.Equal("root", database.User);
        Assert.Null(database.KeyPath);
        HostGroup inner = library.Groups.Single(group => group.Id == database.GroupId);
        Assert.Equal("Database", inner.Name);
        Assert.Equal("Production", library.Groups.Single(group => group.Id == inner.ParentId).Name);
        Assert.Equal(HostKind.Rdp, library.Hosts.Single(host => host.Name == "win").Kind);
        Assert.DoesNotContain(Password, System.Text.Json.JsonSerializer.Serialize(library.Hosts));
    }

    [Fact]
    public void AnExportWithoutFolderFilesTakesItsFoldersFromTheDirectories()
    {
        HostLibrary library = HostImport.FromFinalShell([File("Production/web_connect_config.json", Connection("web", "gone"))]);

        Assert.Equal("Production", library.Groups.Single().Name);
    }

    [Fact]
    public void FoldersInsideEachOtherDoNotGoRoundForEver()
    {
        HostLibrary library = HostImport.FromFinalShell(
        [
            File("conn/a/folder.json", """{"id":"a","name":"A","parent_id":"b"}"""),
            File("conn/b/folder.json", """{"id":"b","name":"B","parent_id":"a"}"""),
            File("conn/x_connect_config.json", Connection("x", "a")),
        ]);

        Assert.Equal(2, library.Groups.Count);
    }

    // As FinalShell 4.6.5 deletes: the files stay as they were, and only sync/deletions.json says what is gone.
    [Fact]
    public void WhatFinalShellNotesAsDeletedStaysOut()
    {
        ImportFile[] files =
        [
            File("conn/a/folder.json", """{"id":"a","name":"Old","parent_id":"root","delete_time":0}"""),
            File("conn/a/b/folder.json", """{"id":"b","name":"Deeper","parent_id":"a","delete_time":0}"""),
            File("conn/a/b/inside_connect_config.json", Connection("inside", "b")),
            File("conn/gone_connect_config.json", Connection("gone", "root")),
            File("conn/kept_connect_config.json", Connection("kept", "root")),
            File("sync/deletions.json", """{"data":{"gone":{"delete_time":1798582138856,"type":1},"a":{"delete_time":1798582188750,"type":2}}}"""),
        ];

        Assert.All(files, file => Assert.True(HostImport.IsFinalShellFile(file.Path)));
        Assert.Equal(["kept"], HostImport.FromFinalShell(files).Hosts.Select(host => host.Name));
    }

    [Fact]
    public void AFolderWithNoConnectionIsRefused() =>
        Assert.Throws<ImportFormatException>(() => HostImport.FromFinalShell([File("notes/readme.txt", "hello")]));
}
