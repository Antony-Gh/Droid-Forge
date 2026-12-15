package com.droidforge.companion.protocol;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertTrue;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import org.junit.Test;

public final class CompanionProtocolTest {

    @Test
    public void hexTokenParsingAndHmacProofVerificationWorkCleanly() {
        String hex = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        byte[] token = CompanionProtocol.parseHexToken(hex);
        assertEquals(32, token.length);

        byte[] serverNonce = new byte[32];
        byte[] clientNonce = new byte[32];
        for (int i = 0; i < 32; i++) {
            serverNonce[i] = (byte) (i + 1);
            clientNonce[i] = (byte) (0xA0 + i);
        }

        byte[] proof = CompanionProtocol.computeAuthProof(token, serverNonce, clientNonce, "companion");
        assertEquals(32, proof.length);
        assertTrue(CompanionProtocol.verifyAuthProof(token, serverNonce, clientNonce, "companion", proof));
        assertFalse(CompanionProtocol.verifyAuthProof(token, serverNonce, clientNonce, "mirror", proof));

        proof[0] ^= (byte) 0xFF;
        assertFalse(CompanionProtocol.verifyAuthProof(token, serverNonce, clientNonce, "companion", proof));
    }

    @Test(expected = IllegalArgumentException.class)
    public void parseHexTokenRejectsInvalidLength() {
        CompanionProtocol.parseHexToken("ABCD");
    }

    @Test
    public void allowlistedRpcVerbsRejectShellAndUnknownMethods() {
        assertTrue(CompanionProtocol.isAllowlistedMethod("companion.ping"));
        assertTrue(CompanionProtocol.isAllowlistedMethod("pim.contacts.export"));
        assertTrue(CompanionProtocol.isAllowlistedMethod("backup.stream"));
        assertTrue(CompanionProtocol.isAllowlistedMethod("mirror.start"));

        assertFalse(CompanionProtocol.isAllowlistedMethod(null));
        assertFalse(CompanionProtocol.isAllowlistedMethod("shell.exec"));
        assertFalse(CompanionProtocol.isAllowlistedMethod("su"));
    }

    @Test
    public void writeAndReadFrameRoundTripsAndMediaHeaderIs16Bytes() throws Exception {
        byte[] payload = "{\"id\":\"1\"}".getBytes(StandardCharsets.UTF_8);
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        CompanionProtocol.writeFrame(out, CompanionProtocol.FRAME_RPC_REQUEST, payload);

        CompanionProtocol.Frame frame = CompanionProtocol.readFrame(new ByteArrayInputStream(out.toByteArray()));
        assertNotNull(frame);
        assertEquals(CompanionProtocol.FRAME_RPC_REQUEST, frame.type);
        assertArrayEquals(payload, frame.payload);

        byte[] mediaHdr = CompanionProtocol.encodeMirrorMediaHeader(
            CompanionProtocol.MEDIA_KIND_VIDEO,
            (byte) (CompanionProtocol.MEDIA_FLAG_CONFIG | CompanionProtocol.MEDIA_FLAG_KEYFRAME),
            123456789L,
            4096
        );
        assertEquals(16, mediaHdr.length);
        ByteBuffer bb = ByteBuffer.wrap(mediaHdr).order(ByteOrder.BIG_ENDIAN);
        assertEquals(CompanionProtocol.MIRROR_PACKET_MAGIC, bb.getShort());
        assertEquals(CompanionProtocol.MEDIA_KIND_VIDEO, bb.get());
        assertEquals(0x03, bb.get());
        assertEquals(123456789L, bb.getLong());
        assertEquals(4096, bb.getInt());
    }
}
