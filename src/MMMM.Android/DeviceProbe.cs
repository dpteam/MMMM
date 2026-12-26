#if MMMM_DEVICE_TEST
using System;
using System.IO;
using System.Threading.Tasks;
using Android.Webkit;
using MMMM.Core.Storage;

namespace MMMM.Droid
{
    // Проба работает только в отдельном пакете QA. В релизе этот файл пустой.
    internal static class DeviceProbe
    {
        internal static async void Start(WebView view)
        {
            try
            {
                // Пустые кадры MPEG-1 Layer III, 128 кбит/с, 44,1 кГц.
                var file = new byte[417 * 700];
                for (int i = 0; i < file.Length; i += 417)
                {
                    file[i] = 255; file[i+1] = 251; file[i+2] = 144;
                }
                var dir = Path.Combine(AppPaths.CacheDir, "ab");
                Directory.CreateDirectory(dir);
                await File.WriteAllBytesAsync(Path.Combine(dir, "ab00112233445566778899aabbccddee.mp3"), file);
                view.EvaluateJavascript("""
                (async function () {
                  const wait = async test => {
                    for (let i=0; i<160; i++) { if (test()) return; await new Promise(resolve=>setTimeout(resolve,100)); }
                    throw Error(String(test));
                  };
                  const click = selector => document.querySelector(selector).click();
                  try {
                    await wait(()=>document.querySelector('.genre-card'));
                    const tr={fileId:'ab00112233445566778899aabbccddee',title:'MMMM QA',artist:'Test',album:'QA',sizeBytes:291900,durationSeconds:18};
                    const pl=await api.localPlaylistCreate('QA');
                    await api.localPlaylistAddTrack(pl.id,tr);
                    app.navigate('localPlaylist',{id:pl.id});
                    await wait(()=>document.querySelector('.track'));
                    if (UI.data.localPlaylist.items[0].title!==tr.title) throw Error('local');
                    await api.localPlaylistDelete(pl.id);
                    console.log('QA local playlist OK');
                    api.playlistGet=async id=>({id,name:'QA',isAlbum:true,trackCount:4});
                    api.playlistTracks=async ()=>({items:[1,2,3].map(i=>({...tr,isRestricted:true,fileId:String(i).repeat(32)})).concat(tr),nextOffset:-1,hasMore:false});
                    app.navigate('playlist',{id:'qa'});
                    await wait(()=>document.querySelectorAll('.track').length===4);
                    Equalizer.configure({equalizerEnabled:true});
                    click('[data-action="play-all"]');
                    await wait(()=>document.getElementById('pl-cur').textContent!=='0:00');
                    console.log('QA album playback OK '+Player.getIndex()+' eq='+Equalizer.isActive());
                    Player.toggle();
                    click('[data-action="download-all"]');
                    await wait(()=>UI.data.downloads.items.some(d=>d.state==='done'||d.state==='failed'));
                    const job=(await api.downloadList()).find(d=>d.fileId===tr.fileId);
                    if(!job || job.state!=='done' || job.receivedBytes!==tr.sizeBytes) throw Error('export');
                    console.log('QA export OK '+job.receivedBytes);
                    app.navigate('settings');
                  } catch(e) { console.error('QA failed '+String(e)+' '+JSON.stringify(e)); }
                })();
                """, null);
            }
            catch (Exception ex) { Log.Error("TEST", ex.Message); }
        }
    }
}
#endif
