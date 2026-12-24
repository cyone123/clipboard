import Foundation
import Testing
@testable import ClipCore

@Test func sharedDocumentsKeepPendingFilesUntilSent() throws {
    let base = FileManager.default.temporaryDirectory
    let first = base.appendingPathComponent("a/报告.pdf")
    let second = base.appendingPathComponent("b/报告.pdf")
    var pending = SharedDocuments()
    pending.add(try #require(URL(string: "https://example.org/report.pdf")))
    pending.add(first)
    pending.add(first)
    pending.add(second)
    #expect(pending.urls == [first, second])
    pending.remove([first])
    #expect(pending.urls == [second])
    pending.remove([second])
    #expect(pending.urls.isEmpty)
}

@Test func sharedDocumentCopiesAreLimitedToSystemInboxes() {
    let base = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    func accepted(_ relative: String) -> Bool {
        SharedDocuments.isInboxCopy(base.appendingPathComponent(relative),
            documents: base.appendingPathComponent("Documents"), temporary: base.appendingPathComponent("tmp"))
    }
    #expect(accepted("Documents/Inbox/a.pdf"))
    #expect(accepted("tmp/com.clipboard.clip.ios-Inbox/a.pdf"))
    #expect(!accepted("Documents/Inbox/../private.txt"))
    #expect(!accepted("Documents/Inbox-other/a.pdf"))
    #expect(!accepted("Library/Clip-Inbox/a.pdf"))
    #expect(!accepted("tmp/a.pdf"))
}
