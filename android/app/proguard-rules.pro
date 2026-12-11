# Keep kotlinx.serialization generated serializers for API models
-keepattributes *Annotation*, InnerClasses
-dontnote kotlinx.serialization.AnnotationsKt

-keepclassmembers class kotlinx.serialization.json.** {
    *** Companion;
}
-keepclasseswithmembers class kotlinx.serialization.json.** {
    kotlinx.serialization.KSerializer serializer(...);
}

-keep,includedescriptorclasses class com.agentremotecontrol.app.data.**$$serializer { *; }
-keepclassmembers class com.agentremotecontrol.app.data.** {
    *** Companion;
}
-keepclasseswithmembers class com.agentremotecontrol.app.data.** {
    kotlinx.serialization.KSerializer serializer(...);
}
