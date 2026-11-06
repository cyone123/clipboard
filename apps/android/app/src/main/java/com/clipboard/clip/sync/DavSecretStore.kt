package com.clipboard.clip.sync

interface DavSecretStore {
    fun load(profile:String):Pair<String,String>?
    fun save(profile:String,user:String,password:String)
    fun remove(profile:String)
}
