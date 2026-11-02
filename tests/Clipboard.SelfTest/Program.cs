using Clip;

var directory = Path.Combine(Path.GetTempPath(), "ClipSelfTest", Guid.NewGuid().ToString("N"));
var repository = new HistoryRepository(directory);
void Check(bool condition, string message) { if (!condition) throw new Exception(message); Console.WriteLine("PASS " + message); }
var a = repository.UpsertText("A", "test");
repository.UpsertText("B", "test");
var repeated = repository.UpsertText("A", "test");
Check(repository.Search().Count == 2 && a.Id == repeated.Id && repeated.CopyCount == 2, "repeat capture updates one item");
repository.UpsertText("a", null); repository.UpsertText("A\n", null); repository.UpsertText("A\r\n", null);
Check(repository.Search().Count == 5, "case and line endings retain identity");
var reopened = new HistoryRepository(directory);
Check(reopened.Search().Count == 5, "committed history survives reopen");
Check(reopened.Search("B").Single().Text == "B", "search filters text");
Console.WriteLine("Temporary test data: " + directory);
