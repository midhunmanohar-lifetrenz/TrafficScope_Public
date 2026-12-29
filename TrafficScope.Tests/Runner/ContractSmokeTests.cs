using TrafficScope.Core.Runner;

namespace TrafficScope.Tests.Runner;

public class ContractSmokeTests
{
    [Fact]
    public void RunCollection_round_trips_through_RunJson()
    {
        var req = new RequestItem
        {
            Name = "Create item", Method = "POST", Url = "{{baseUrl}}/items",
            Headers = { new KeyValueItem("Content-Type", "application/json") },
            Body = new RequestBody { Mode = BodyMode.Raw, Language = "json", Raw = "{\"code\":\"{{code}}\",\"qty\":{{qty}}}" },
            SuccessRule = new SuccessRule { All = { Condition.JsonEqualsText("$.status", "OK") } },
        };
        var c = new RunCollection
        {
            Name = "Items",
            Variables = { new Variable("baseUrl", "https://api.shop.test"), new Variable("empty", null) },
            Auth = new AuthSpec { Type = AuthType.Bearer, Values = { [AuthSpec.Token] = "{{token}}" } },
            Items = { new CollectionFolder { Name = "F", Items = { req } } },
        };

        var json = RunJson.Serialize(c, indented: true);
        var back = RunJson.Deserialize<RunCollection>(json)!;

        Assert.Equal(RunJson.Serialize(c), RunJson.Serialize(back));
        var r = back.FindRequest(req.Id)!;
        Assert.Equal("{\"code\":\"{{code}}\",\"qty\":{{qty}}}", r.Body.Raw);
        Assert.Null(back.Variables[1].Value); // null stays null, not ""
        Assert.Equal(AuthType.Bearer, back.EffectiveAuth(req.Id)!.Type);
        Assert.Single(back.FolderPath(req.Id)!);
        Assert.True(r.SuccessRule!.HasBodyCondition);
        Assert.Contains("\"kind\": \"folder\"", json);
    }

    [Fact]
    public void Models_construct_and_journal_records_round_trip()
    {
        JournalRecord rec = new DoneRecord { Row = 3, Attempt = 1, Outcome = Outcome.Unknown, Ms = 12, At = DateTime.UtcNow };
        var back = RunJson.Deserialize<JournalRecord>(RunJson.Serialize(rec));
        var done = Assert.IsType<DoneRecord>(back);
        Assert.Equal(Outcome.Unknown, done.Outcome);

        var pr = new PreparedRequest
        {
            Method = "POST", Url = "http://127.0.0.1:1/x", Uri = new Uri("http://127.0.0.1:1/x"),
            Headers = { new("Authorization", "Bearer s3cret"), new("X-Key", "s3cret") },
            Body = "{\"k\":\"s3cret\"}"u8.ToArray(), SecretValues = { "s3cret" },
        };
        var red = pr.Redacted();
        Assert.DoesNotContain("s3cret", RunJson.Serialize(red));
        Assert.Equal(64, pr.RequestHash.Length);

        Assert.Equal("5 rows to api.shop.test", RunPlan.ConfirmationFor(5, "api.shop.test"));
        Assert.True(HttpMethods.IsWrite("POST"));
        Assert.False(HttpMethods.IsWrite("GET"));
        Assert.True(ExportFilter.FailedAndUnknown.Includes(Outcome.Unknown));

        var row = new DataRow { Number = 1, Cells = ["007731", null], Columns = ["code", "n"] };
        Assert.Equal("007731", row.Get("code"));
        Assert.Null(row.Get("n"));
        Assert.NotEqual(row.RowHash(), new DataRow { Number = 1, Cells = ["007731", ""], Columns = ["code", "n"] }.RowHash());
    }
}
