# Keep the standalone app_process mirroring entrypoint invoked via:
#   adb shell CLASSPATH=... app_process / com.droidforge.companion.mirror.MirrorServerMain
-keep public class com.droidforge.companion.mirror.MirrorServerMain {
    public static void main(java.lang.String[]);
}

# Preserve DFCP/1 method names and debuggable stack traces on uncaught companion/mirror exceptions
-keepattributes SourceFile,LineNumberTable
