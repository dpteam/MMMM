using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.OS;
using Android.Provider;
using Uri = Android.Net.Uri;
using Log = MMMM.Core.Storage.Log;

namespace MMMM.Droid
{
    internal static class MusicExport
    {
        internal const string MusicFolder = "Music/MMMM";
        private const string Mime = "audio/mpeg";
        private const string DirectoryMime = "vnd.android.document/directory";
        // Два параллельных экспорта в один новый альбом не должны создавать две папки.
        private static readonly SemaphoreSlim TreeGate = new SemaphoreSlim(1, 1);

        internal static async Task<string> WriteAsync(ContentResolver resolver, string folder,
            string[] directories, string name, Stream source, CancellationToken ct)
        {
            try
            {
                if (string.IsNullOrEmpty(folder) && Build.VERSION.SdkInt >= BuildVersionCodes.Q)
                    return await PublishAsync(resolver, directories, name, source, ct).ConfigureAwait(false);

                Uri tree = Uri.Parse(folder);
                if (tree?.Scheme != "content" || !DocumentsContract.IsTreeUri(tree))
                    throw new UnauthorizedAccessException("Выберите папку заново");
                await TreeGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    Uri parent = DocumentsContract.BuildDocumentUriUsingTree(tree, DocumentsContract.GetTreeDocumentId(tree));
                    foreach (string part in directories)
                    {
                        ct.ThrowIfCancellationRequested();
                        parent = Find(resolver, parent, part, DirectoryMime, -1) ??
                            DocumentsContract.CreateDocument(resolver, parent, DirectoryMime, part) ??
                            throw new IOException("Не удалось создать папку");
                    }
                    Uri existing = Find(resolver, parent, name, Mime, source.Length);
                    if (existing != null) return existing.ToString();
                    Uri file = DocumentsContract.CreateDocument(resolver, parent, Mime, name)
                        ?? throw new IOException("Не удалось создать файл");
                    return await CopyAsync(resolver, file, source, false, ct).ConfigureAwait(false);
                }
                finally { TreeGate.Release(); }
            }
            catch (Java.Lang.SecurityException ex)
            {
                throw new UnauthorizedAccessException("Выберите папку заново", ex);
            }
        }

        private static Uri Find(ContentResolver resolver, Uri parent, string name, string mime, long size)
        {
            using var children = DocumentsContract.BuildChildDocumentsUriUsingTree(parent, DocumentsContract.GetDocumentId(parent));
            using var cursor = resolver.Query(children, new[] { "document_id", "_display_name", "mime_type", "_size" }, null, null, null)
                ?? throw new IOException("Не удалось прочитать папку");
            while (cursor.MoveToNext())
            {
                if (cursor.GetString(1) == name && cursor.GetString(2) == mime && (size < 0 || cursor.GetLong(3) == size))
                    return DocumentsContract.BuildDocumentUriUsingTree(parent, cursor.GetString(0));
            }
            return null;
        }

        private static async Task<string> PublishAsync(ContentResolver resolver, string[] directories,
            string name, Stream source, CancellationToken ct)
        {
            string path = MusicFolder + "/" + (directories.Length == 0 ? "" : string.Join('/', directories) + "/");
            var collection = MediaStore.Audio.Media.GetContentUri("external_primary");
            using (var cursor = resolver.Query(collection, new[] { "_id", "_size" },
                "relative_path=? AND _display_name=? AND is_pending=0", new[] { path, name }, null))
            {
                while (cursor != null && cursor.MoveToNext())
                    if (cursor.GetLong(1) == source.Length) return ContentUris.WithAppendedId(collection, cursor.GetLong(0)).ToString();
            }

            ct.ThrowIfCancellationRequested();
            using var values = new ContentValues();
            values.Put("relative_path", path);
            values.Put("_display_name", name);
            values.Put("mime_type", Mime);
            values.Put("is_pending", 1);
            var file = resolver.Insert(collection, values) ?? throw new IOException("MediaStore не создал запись");
            return await CopyAsync(resolver, file, source, true, ct).ConfigureAwait(false);
        }

        private static async Task<string> CopyAsync(ContentResolver resolver, Uri file, Stream source, bool media, CancellationToken ct)
        {
            try
            {
                using (var output = resolver.OpenOutputStream(file, "w") ?? throw new IOException("Нет потока для записи"))
                    await source.CopyToAsync(output, 65536, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (media)
                {
                    // Плееры увидят запись только после закрытия потока.
                    using var ready = new ContentValues();
                    ready.Put("is_pending", 0);
                    if (resolver.Update(file, ready, null, null) != 1) throw new IOException("Ошибка публикации в Music");
                }
                return file.ToString();
            }
            catch
            {
                try
                {
                    if (media) resolver.Delete(file, null, null);
                    else DocumentsContract.DeleteDocument(resolver, file);
                }
                catch (Exception ex) { Log.Warn("EXPORT", ex.Message); }
                throw;
            }
        }
    }
}
