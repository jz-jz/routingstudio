package com.routingstudio.routing_studio

import android.content.ContentProvider
import android.content.ContentValues
import android.database.Cursor
import android.database.MatrixCursor
import android.net.Uri
import android.os.ParcelFileDescriptor
import android.provider.OpenableColumns
import java.io.File
import java.io.FileNotFoundException

class UpdatePackageProvider : ContentProvider() {
    override fun onCreate() = true

    private fun packageFile(uri: Uri): File {
        val app = requireNotNull(context)
        if (uri.scheme != "content" || uri.authority != app.packageName + ".updates" ||
            uri.path != "/update.apk" || uri.query != null || uri.fragment != null)
            throw FileNotFoundException("未知更新文件。")
        return File(app.cacheDir, "routingstudio-update.apk")
    }

    override fun openFile(uri: Uri, mode: String): ParcelFileDescriptor {
        if (mode != "r") throw FileNotFoundException("更新包仅允许读取。")
        return ParcelFileDescriptor.open(packageFile(uri), ParcelFileDescriptor.MODE_READ_ONLY)
    }

    override fun getType(uri: Uri): String {
        packageFile(uri)
        return "application/vnd.android.package-archive"
    }

    override fun query(uri: Uri, projection: Array<out String>?, selection: String?, selectionArgs: Array<out String>?, sortOrder: String?): Cursor {
        val file = packageFile(uri)
        val supported = arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE)
        val columns = (projection ?: supported).filter { it in supported }.distinct().toTypedArray()
        return MatrixCursor(columns).apply {
            addRow(columns.map { if (it == OpenableColumns.DISPLAY_NAME) "RoutingStudio-update.apk" else file.length() })
        }
    }

    override fun insert(uri: Uri, values: ContentValues?): Uri = throw UnsupportedOperationException()
    override fun update(uri: Uri, values: ContentValues?, selection: String?, selectionArgs: Array<out String>?): Int = throw UnsupportedOperationException()
    override fun delete(uri: Uri, selection: String?, selectionArgs: Array<out String>?): Int = throw UnsupportedOperationException()
}
