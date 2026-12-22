using AgentTable.Application;
using AgentTable.Core;

namespace AgentTable.Tests;

public abstract class TestWorkspace : IDisposable
{
    protected readonly string Root = Directory.CreateTempSubdirectory("agenttable-test-").FullName;
    protected string Xml => Path.Combine(Root, "Item.table.xml");
    protected string Xlsx => Path.Combine(Root, "Item.xlsx");

    protected Workspace Seed()
    {
        File.WriteAllText(Xml, """
            <table name="Item" index="id" comment="Items">
              <field no="1" name="id" type="int" min="1" />
              <field no="2" name="name" type="string" unique="true" maxLength="32" comment="Name" />
              <field no="3" name="price" type="int" min="0" default="0" />
              <field no="4" name="can_sell" type="bool" default="false" />
            </table>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "1", ["name"] = "Café voucher", ["price"] = "100" });
        return ws;
    }

    protected Workspace Replace(string before, string after)
    {
        var xml = File.ReadAllText(Xml);
        Assert.Contains(before, xml);
        File.WriteAllText(Xml, xml.Replace(before, after));
        return new Workspace(Root);
    }

    protected static TableError Error(string code, Action action)
    {
        var error = Assert.Throws<TableError>(action);
        Assert.Equal(code, error.Code);
        return error;
    }

    public void Dispose()
    {
        Directory.Delete(Root, recursive: true);
        GC.SuppressFinalize(this);
    }
}
