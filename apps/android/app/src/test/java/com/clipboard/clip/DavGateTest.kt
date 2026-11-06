package com.clipboard.clip

import com.clipboard.clip.sync.*
import org.junit.Assert.*
import org.junit.Test

class DavGateTest {
    @Test fun budgetCooldownAuthorizationAndCancellation() {
        val state=mutableMapOf<String,String>(); var now=0L; var active=true
        val gate=DavRequestGate({state[it]},{state.putAll(it)},true,{active},{now})
        repeat(240){gate.before()}; assertTrue(runCatching {gate.before()}.exceptionOrNull() is DavPausedException)
        now=1800000;gate.before();assertEquals("1",state["requests"])
        runCatching {gate.execute {throw DavException(429,10)}};assertEquals("1810000",state["cooldown"])
        now+=11000;runCatching {gate.execute {throw DavException(401)}};assertEquals("true",state["blocked"])
        active=false;assertTrue(runCatching {gate.before()}.exceptionOrNull() is kotlinx.coroutines.CancellationException)
    }
}
