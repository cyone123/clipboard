package com.clipboard.clip

import android.content.Context
import android.database.Cursor
import android.database.MatrixCursor
import android.net.Uri
import android.os.CancellationSignal
import android.os.ParcelFileDescriptor
import android.provider.DocumentsContract as Docs
import android.provider.DocumentsProvider
import androidx.test.core.app.ApplicationProvider
import com.clipboard.clip.lan.*
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.shadows.ShadowContentResolver
import java.io.File

@RunWith(RobolectricTestRunner::class) @Config(sdk=[34])
class BatchStorageTest {
    @Test fun publicationFailureAndRestartCleanOnlyUnfinishedDocuments() {
        val context=ApplicationProvider.getApplicationContext<Context>()
        val provider=Robolectric.buildContentProvider(TreeProvider::class.java).create(android.content.pm.ProviderInfo().apply {
            authority="clip.batch.test";exported=true;grantUriPermissions=true
            readPermission="android.permission.MANAGE_DOCUMENTS";writePermission="android.permission.MANAGE_DOCUMENTS"
        }).get()
        ShadowContentResolver.registerProviderInternal("clip.batch.test",provider)
        File(provider.root,"target").mkdirs()
        val storage=BatchStorage(context,FileTransferStorage(context));val tree=Docs.buildTreeDocumentUri("clip.batch.test","target")
        val items=listOf(BatchItem("1".repeat(32),"file","saved.txt",3),BatchItem("2".repeat(32),"file","failed.txt",3),BatchItem("3".repeat(32),"file","interrupted.txt",3))
        storage.preflight(tree,items);val folder=storage.Folder(tree,items)
        folder.prepare(items[0]).use { it.stream.write(byteArrayOf(1,2,3));it.save(items[0]) }
        provider.denyRename=true
        assertTrue(runCatching { folder.prepare(items[1]).use { it.stream.write(byteArrayOf(4,5,6));it.save(items[1]) } }.isFailure)
        provider.denyRename=false
        val interrupted=folder.prepare(items[2]);interrupted.stream.write(byteArrayOf(7,8,9));interrupted.stream.close()
        assertTrue(provider.root.walkTopDown().any { it.name.endsWith(".part") })
        BatchStorage(context,FileTransferStorage(context)).recover()
        assertArrayEquals(byteArrayOf(1,2,3),File(provider.root,"target/saved.txt").readBytes())
        assertFalse(File(provider.root,"target/failed.txt").exists());assertFalse(File(provider.root,"target/interrupted.txt").exists())
        assertTrue(provider.root.walkTopDown().none { it.name.endsWith(".part") })
        assertTrue(context.getSharedPreferences("lan-file-transfer",0).all.keys.none { it.startsWith("v2.pending.") })
        interrupted.close();provider.root.deleteRecursively()
    }
    @Test fun providerTreeKeepsEmptyDirectoriesAndUnknownSizeFiles() {
        val context=ApplicationProvider.getApplicationContext<Context>()
        val provider=Robolectric.buildContentProvider(TreeProvider::class.java).create(android.content.pm.ProviderInfo().apply {
            authority="clip.batch.test"; exported=true; grantUriPermissions=true
            readPermission="android.permission.MANAGE_DOCUMENTS"; writePermission="android.permission.MANAGE_DOCUMENTS"
        }).get()
        ShadowContentResolver.registerProviderInternal("clip.batch.test",provider)
        val root=provider.root
        File(root,"source/空").mkdirs(); File(root,"source/zero").writeBytes(byteArrayOf()); File(root,"source/unknown.bin").writeText("unknown bytes")
        File(root,"target").mkdirs(); File(root,"target/source").mkdirs(); File(root,"target/source/existing").writeText("keep")
        val source=Docs.buildTreeDocumentUri("clip.batch.test","source")
        val target=Docs.buildTreeDocumentUri("clip.batch.test","target")
        val storage=BatchStorage(context,FileTransferStorage(context))
        val scan=storage.scan(listOf(source),{false}) { _,_,_ -> }
        assertEquals(emptyList<String>(),scan.errors); assertEquals(4,scan.items.size)
        assertNull(scan.items.single { it.path.endsWith("unknown.bin") }.size)
        assertTrue(runCatching { storage.preflight(null,scan.items) }.isFailure)
        storage.preflight(target,scan.items)
        val folder=storage.Folder(target,scan.items)
        for(item in scan.items) {
            if(item.kind=="directory") folder.directory(item)
            else folder.prepare(item).use { output -> storage.open(scan.sources.getValue(item.id)).use { it.copyTo(output.stream) }; output.save(item) }
        }
        assertEquals("keep",File(root,"target/source/existing").readText())
        assertTrue(File(root,"target/source (1)/空").isDirectory)
        assertArrayEquals(byteArrayOf(),File(root,"target/source (1)/zero").readBytes())
        assertEquals("unknown bytes",File(root,"target/source (1)/unknown.bin").readText())
        val file=scan.items.first { it.kind=="file" }
        folder.prepare(file).use { it.stream.write(1) }
        assertTrue(root.walkTopDown().none { it.name.endsWith(".part") })
        provider.denyCreate=true
        assertTrue(runCatching { storage.preflight(target,scan.items) }.isFailure)
        root.deleteRecursively()
    }
}

class TreeProvider:DocumentsProvider() {
    lateinit var root:File
    var denyCreate=false
    var denyRename=false
    val unreadable=mutableSetOf<String>()
    val unknownSizes=mutableSetOf<String>()
    companion object { var validationRoot:File?=null }
    override fun onCreate():Boolean { root=validationRoot?:File(requireNotNull(context).cacheDir,"tree-${batchId()}").apply { mkdirs() }; return true }
    private val columns=arrayOf(Docs.Document.COLUMN_DOCUMENT_ID,Docs.Document.COLUMN_DISPLAY_NAME,Docs.Document.COLUMN_MIME_TYPE,Docs.Document.COLUMN_FLAGS,Docs.Document.COLUMN_SIZE,Docs.Document.COLUMN_LAST_MODIFIED)
    private fun file(id:String)=File(root,id)
    override fun isChildDocument(parentDocumentId:String,documentId:String)=documentId.startsWith(parentDocumentId+"/")
    override fun queryRoots(projection:Array<out String>?):Cursor=MatrixCursor(arrayOf("root_id"))
    private fun cursor(files:List<File>,projection:Array<out String>?):Cursor {
        val fields=projection?:columns
        return MatrixCursor(fields).apply {
            files.forEach { f -> addRow(fields.map<String,Any?> { c -> when(c) {
                Docs.Document.COLUMN_DOCUMENT_ID->f.relativeTo(root).invariantSeparatorsPath
                Docs.Document.COLUMN_DISPLAY_NAME->f.name
                Docs.Document.COLUMN_MIME_TYPE->if(f.isDirectory) Docs.Document.MIME_TYPE_DIR else "application/octet-stream"
                Docs.Document.COLUMN_FLAGS->Docs.Document.FLAG_DIR_SUPPORTS_CREATE or Docs.Document.FLAG_SUPPORTS_WRITE or Docs.Document.FLAG_SUPPORTS_RENAME or Docs.Document.FLAG_SUPPORTS_DELETE
                Docs.Document.COLUMN_SIZE->if(f.name=="unknown.bin" || f.relativeTo(root).invariantSeparatorsPath in unknownSizes) null else f.length()
                Docs.Document.COLUMN_LAST_MODIFIED->f.lastModified()
                else->null
            } }.toTypedArray()) }
        }
    }
    override fun queryDocument(documentId:String,projection:Array<out String>?):Cursor=cursor(listOf(file(documentId)),projection)
    override fun queryChildDocuments(parentDocumentId:String,projection:Array<out String>?,sortOrder:String?):Cursor=cursor(file(parentDocumentId).listFiles().orEmpty().sortedBy { it.name },projection)
    override fun openDocument(documentId:String,mode:String,signal:CancellationSignal?):ParcelFileDescriptor { if(documentId in unreadable) throw java.io.FileNotFoundException("Simulated revoked read");return ParcelFileDescriptor.open(file(documentId),ParcelFileDescriptor.parseMode(mode)) }
    override fun createDocument(parentDocumentId:String,mimeType:String,displayName:String):String {
        check(!denyCreate); val target=File(file(parentDocumentId),displayName)
        check(if(mimeType==Docs.Document.MIME_TYPE_DIR) target.mkdir() else target.createNewFile()); return target.relativeTo(root).invariantSeparatorsPath
    }
    override fun renameDocument(documentId:String,displayName:String):String { check(!denyRename) { "Simulated provider publication failure" };val source=file(documentId);val target=File(source.parentFile,displayName);check(source.renameTo(target));return target.relativeTo(root).invariantSeparatorsPath }
    override fun deleteDocument(documentId:String) { check(file(documentId).delete()) }
}

