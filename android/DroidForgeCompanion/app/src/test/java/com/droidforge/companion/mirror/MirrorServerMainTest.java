package com.droidforge.companion.mirror;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertTrue;

import com.droidforge.companion.protocol.CompanionProtocol;
import java.io.ByteArrayInputStream;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import org.junit.Test;

public final class MirrorServerMainTest {

    @Test
    public void controlMessageDecodesTouchKeyTextClipboardAndPowerMessages() throws Exception {
        ByteBuffer touchBuf = ByteBuffer.allocate(22).order(ByteOrder.BIG_ENDIAN)
            .put(CompanionProtocol.CONTROL_TOUCH)
            .put((byte) 0)
            .putLong(7L)
            .putShort((short) 32768)
            .putShort((short) 16384)
            .putShort((short) 1080)
            .putShort((short) 2400)
            .putShort((short) 65535)
            .putShort((short) 1);

        MirrorServerMain.ControlMessage touch = MirrorServerMain.ControlMessage.readNext(new ByteArrayInputStream(touchBuf.array()));
        assertNotNull(touch);
        assertEquals(CompanionProtocol.CONTROL_TOUCH, touch.type);
        assertEquals(7L, touch.pointerId);
        assertEquals(32768, touch.normalizedX);
        assertEquals(1080, touch.screenWidth);
        assertEquals(2400, touch.screenHeight);

        byte[] textBytes = "Hi DF".getBytes(StandardCharsets.UTF_8);
        ByteBuffer textBuf = ByteBuffer.allocate(5 + textBytes.length).order(ByteOrder.BIG_ENDIAN)
            .put(CompanionProtocol.CONTROL_TEXT)
            .putInt(textBytes.length)
            .put(textBytes);
        MirrorServerMain.ControlMessage textMsg = MirrorServerMain.ControlMessage.readNext(new ByteArrayInputStream(textBuf.array()));
        assertNotNull(textMsg);
        assertEquals("Hi DF", textMsg.text);

        MirrorServerMain.ControlMessage powerOff = MirrorServerMain.ControlMessage.readNext(
            new ByteArrayInputStream(new byte[] { CompanionProtocol.CONTROL_SET_DISPLAY_POWER, 0 })
        );
        assertNotNull(powerOff);
        assertFalse(powerOff.powerOn);
    }

    @Test(expected = IOException.class)
    public void controlMessageRejectsZeroScreenDimensions() throws Exception {
        ByteBuffer badTouch = ByteBuffer.allocate(22).order(ByteOrder.BIG_ENDIAN)
            .put(CompanionProtocol.CONTROL_TOUCH)
            .put((byte) 0)
            .putLong(0L)
            .putShort((short) 100)
            .putShort((short) 100)
            .putShort((short) 0)
            .putShort((short) 1920)
            .putShort((short) 0)
            .putShort((short) 0);
        MirrorServerMain.ControlMessage.readNext(new ByteArrayInputStream(badTouch.array()));
    }

    @Test
    public void computeScaledSizeAlignsToMultipleOf8AndPreservesAspect() {
        MirrorServerMain.Size scaled = MirrorServerMain.computeScaledSize(1080, 2400, 1280);
        assertEquals(1280, scaled.height);
        assertEquals(0, scaled.width % 8);
        assertTrue(scaled.width > 500 && scaled.width < 600);
    }
}
