plugins {
    id("com.android.application")
}

android {
    namespace = "com.droidforge.companion"
    compileSdk = 35

    defaultConfig {
        applicationId = "com.droidforge.companion"
        minSdk = 26
        targetSdk = 35
        versionCode = 1
        versionName = "2.0.0-alpha.1"
    }

    signingConfigs {
        val keystorePath = System.getenv("DROIDFORGE_ANDROID_KEYSTORE")
        if (!keystorePath.isNullOrBlank()) {
            create("release") {
                storeFile = file(keystorePath)
                storePassword = System.getenv("DROIDFORGE_ANDROID_STORE_PASSWORD") ?: ""
                keyAlias = System.getenv("DROIDFORGE_ANDROID_KEY_ALIAS") ?: ""
                keyPassword = System.getenv("DROIDFORGE_ANDROID_KEY_PASSWORD") ?: ""
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = false
            signingConfig = signingConfigs.findByName("release") ?: signingConfigs.getByName("debug")
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    testOptions {
        unitTests.isReturnDefaultValues = true
    }
}

dependencies {
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20240303")
}
