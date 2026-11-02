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
var images=new ImageStore(directory);
var pixels=new byte[]{0,0,255,128,255,0,0,255};
using var bitmap=Windows.Graphics.Imaging.SoftwareBitmap.CreateCopyFromBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(pixels),Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,2,1,Windows.Graphics.Imaging.BitmapAlphaMode.Straight);
var dib=DibCodec.Encode(bitmap);
using var decoded=DibCodec.Decode(dib);
var roundtrip=new byte[8];decoded.CopyToBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(roundtrip));
Check(pixels.SequenceEqual(roundtrip),"DIBV5 preserves BGRA pixels and alpha");
var imported=await images.ImportAsync(dib,"DIB");
Check(imported.Representation=="normalized" && imported.Width==2 && imported.Height==1 && File.Exists(images.ThumbnailPath(imported.Hash)),"DIB imports as PNG with separate thumbnail");
var original=await File.ReadAllBytesAsync(images.OriginalPath(imported.Hash));
var again=await images.ImportAsync(original,"PNG");
Check(again.Hash==imported.Hash && original.SequenceEqual(await File.ReadAllBytesAsync(images.OriginalPath(again.Hash))),"PNG original bytes retained on repeat import");
bool rejected=false;try{ImageStore.ValidateDimensions(100000,100000);}catch(InvalidDataException){rejected=true;}
Check(rejected,"pixel limit rejects oversized dimensions");
rejected=false;try{await images.ImportAsync(new byte[]{0,1,2},"PNG");}catch{rejected=true;}
Check(rejected,"invalid encoded image rejected");
