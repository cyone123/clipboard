package com.clipboard.clip

import com.clipboard.clip.platform.*
import org.junit.Test
import org.junit.Assert.*
class EnhancementStateTest {
    @Test fun onlyListeningIsAvailable() {
        EnhancementPhase.entries.forEach {
            assertEquals(it == EnhancementPhase.Listening, EnhancementState(true, it).capability == CaptureCapability.Available)
        }
    }
    @Test fun authorizationAndFailureRemainDistinct() {
        assertEquals(CaptureCapability.PermissionRequired, EnhancementState(true, EnhancementPhase.PermissionRequired).capability)
        assertEquals(CaptureCapability.Error, EnhancementState(true, EnhancementPhase.Degraded).capability)
        assertFalse(EnhancementState().wanted)
    }
}
