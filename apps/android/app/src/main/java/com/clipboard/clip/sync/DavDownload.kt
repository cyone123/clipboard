package com.clipboard.clip.sync

import com.clipboard.clip.lan.*
import org.json.JSONObject
import java.io.File
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive

object DavDownload {
    suspend fun run(transport: WebDavTransport,asset: JSONObject,directory: File,install: suspend (File)->Unit): Boolean {
        directory.mkdirs(); val transfer=LanBlobTransfer(directory); val hash=asset.getString("payloadHash"); val size=asset.getLong("byteSize")
        val metadata=File(directory,"$hash.length"); val part=File(directory,"$hash.part")
        if(!metadata.isFile || metadata.readText()!=size.toString()) { part.delete(); metadata.writeText(size.toString()) }
        var offset=transfer.offset(asset); val context=currentCoroutineContext()
        while(offset<size) {
            context.ensureActive(); val count=minOf(LanProtocol.CHUNK_SIZE.toLong(),size-offset).toInt()
            val bytes=transport.request("GET","blobs/${hash.take(2)}/$hash",headers=mapOf("Range" to "bytes=$offset-${offset+count-1}"),limit=size.toInt()) ?: return false
            if(transport.lastStatus==206) {
                require(bytes.isNotEmpty() && bytes.size<=count && transport.lastRange=="bytes $offset-${offset+bytes.size-1}/$size")
                if(transfer.append(asset,offset,bytes,install)) { metadata.delete(); return true }; offset+=bytes.size
            } else {
                require(transport.lastStatus==200 && bytes.size.toLong()==size); part.delete(); offset=0
                while(offset<size) { val chunk=bytes.copyOfRange(offset.toInt(),minOf(bytes.size.toLong(),offset+LanProtocol.CHUNK_SIZE).toInt())
                    if(transfer.append(asset,offset,chunk,install)) { metadata.delete(); return true }; offset+=chunk.size }
            }
        }; return false
    }
}
