package org.sonicroute.android;

import android.media.MediaCodecInfo;
import android.media.MediaCodecList;
import android.os.Build;
import android.util.Range;
import org.json.JSONArray;
import org.json.JSONObject;
import java.util.TreeSet;

/** A one-shot query for the visible device settings page. */
public final class EncoderCatalog {
    public static void main(String[] args) throws Exception {
        JSONObject result = new JSONObject();
        TreeSet<String> audio = new TreeSet<>(), video = new TreeSet<>(), hevc = new TreeSet<>();
        JSONObject details = new JSONObject();
        for (MediaCodecInfo codec : new MediaCodecList(MediaCodecList.REGULAR_CODECS).getCodecInfos()) {
            if (!codec.isEncoder() || codec.isAlias()) continue;
            JSONObject meta = new JSONObject();
            boolean matched = false;
            for (String type : codec.getSupportedTypes()) {
                String group;
                if ("audio/opus".equalsIgnoreCase(type)) { audio.add(codec.getName()); group = "audio"; }
                else if ("video/avc".equalsIgnoreCase(type)) { video.add(codec.getName()); group = "video"; }
                else if ("video/hevc".equalsIgnoreCase(type)) { hevc.add(codec.getName()); group = "hevc"; }
                else continue;
                matched = true;
                try {
                    MediaCodecInfo.CodecCapabilities caps = codec.getCapabilitiesForType(type);
                    JSONObject limits = new JSONObject();
                    if ("audio".equals(group)) {
                        MediaCodecInfo.AudioCapabilities audioCaps = caps.getAudioCapabilities();
                        if (audioCaps != null) putRange(limits, "bitrate", audioCaps.getBitrateRange());
                    } else {
                        MediaCodecInfo.VideoCapabilities videoCaps = caps.getVideoCapabilities();
                        if (videoCaps != null) {
                            putRange(limits, "bitrate", videoCaps.getBitrateRange());
                            putRange(limits, "fps", videoCaps.getSupportedFrameRates());
                        }
                    }
                    if (limits.length() != 0) meta.put(group, limits);
                } catch (RuntimeException ignored) {
                    // Keep the reported encoder selectable when vendor capability metadata is unavailable.
                }
            }
            if (matched) {
                if (Build.VERSION.SDK_INT >= 29) {
                    meta.put("hw", codec.isHardwareAccelerated());
                    meta.put("sw", codec.isSoftwareOnly());
                }
                details.put(codec.getName(), meta);
            }
        }
        result.put("audio", new JSONArray(audio));
        result.put("video", new JSONArray(video));
        result.put("hevc", new JSONArray(hevc));
        result.put("details", details);
        System.out.println(result.toString());
    }

    private static void putRange(JSONObject target, String key, Range<Integer> range) throws org.json.JSONException {
        if (range != null)
            target.put(key, new JSONArray().put(range.getLower()).put(range.getUpper()));
    }
}
