//! Only the browser reads the QR query. The HTML response never interpolates a pairing secret.

use crate::auth::random_hex;
use crate::{Result, TransferMode};

pub struct Page {
    pub html: String,
    pub csp: String,
}

fn escape(text: &str) -> String {
    text.replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
        .replace('\'', "&#39;")
}

pub fn render(mode: TransferMode, device: &str) -> Result<Page> {
    let nonce = random_hex::<16>()?;
    let csp = format!("Content-Security-Policy: default-src 'self'; script-src 'nonce-{nonce}'; style-src 'nonce-{nonce}'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; object-src 'none'\r\n");
    let (title, accept, download) = match mode {
        TransferMode::Save => ("局域网传档", ".sav,.rpgsave,.json,.zip", "下载存档"),
        TransferMode::Mod => ("局域网导入 Mod", ".zip", "查看可下载的 Mod"),
    };
    let device = escape(device);
    let limit = mode.zip_limit() >> 20;
    let timeout = mode.timeout().as_millis();
    let script = SCRIPT;
    let html = format!(
        r#"<!doctype html>
<html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>{title}</title><style nonce="{nonce}">
body{{color:#143348;background:#eef5f5;font:16px/1.6 system-ui;margin:6vh auto;max-width:34rem;padding:1rem}}
main{{padding:1.6rem;border-radius:1rem;background:white;box-shadow:0 10px 40px #18405012}}
label,small,output,progress{{display:block;margin:1rem 0;overflow-wrap:anywhere}}progress{{width:100%}}
label{{border:2px dashed #679899;border-radius:.8rem;padding:1.5rem;text-align:center;cursor:pointer}}
button,input{{padding:.7rem;margin:.25rem;border-radius:.5rem;border:1px solid #a7c6c9;font:inherit;max-width:90%}}
button{{cursor:pointer;color:white;background:#006963}}button:disabled{{opacity:.45;cursor:default}}
</style></head><body><main><small>LWSMF · {device}</small><h1>{title}</h1>
<input id="pin" type="password" inputmode="numeric" maxlength="6" autocomplete="off" placeholder="6 位配对码" aria-label="配对码">
<label id="drop">点击选择文件或拖拽到这里<input id="files" multiple type="file" accept="{accept}"></label>
<small>{accept} · 最多 20 个文件 · 单档 32 MiB · ZIP {limit} MiB</small>
<button id="send" disabled>开始上传</button><button id="get">{download}</button><button id="cancel" disabled>取消</button>
<progress id="bar" value="0" max="1"></progress><output id="msg" aria-live="polite"></output><div id="mods"></div>
</main><script nonce="{nonce}">const limit={limit},timeout={timeout};{script}</script></body></html>"#
    );
    Ok(Page { html, csp })
}

const SCRIPT: &str = r#"
'use strict';
const byId=id=>document.getElementById(id), pin=byId('pin'), files=byId('files'), drop=byId('drop'),
      send=byId('send'), get=byId('get'), cancel=byId('cancel'), bar=byId('bar'), msg=byId('msg'), mods=byId('mods');
const code=new URLSearchParams(location.search).get('token');
if(location.search) history.replaceState(null,'','/');
if(code) pin.hidden=true;
let active=null, selected=[];
function refresh(){
  cancel.disabled=!active; get.disabled=files.disabled=!!active; send.disabled=!!active||!selected.length;
}
function choose(list){
  if(active)return;
  selected=Array.from(list);
  if(selected.length>20||selected.some(file=>!file.size||file.size>limit*1048576||(limit===512&&!/\.zip$/i.test(file.name)))){
    selected=[];msg.textContent='请检查文件类型、数量和大小';
  }else msg.textContent=selected.map(file=>file.name).join(' · ');
  refresh();
}
files.onchange=()=>choose(files.files);
drop.ondragover=event=>event.preventDefault();
drop.ondrop=event=>{event.preventDefault();choose(event.dataTransfer.files)};
cancel.onclick=()=>active?.abort();
function transfer(path,data,name){
  if(active)return;
  const key=code||pin.value;
  if(!/^\d{6}$/.test(key)){msg.textContent='请输入 6 位配对码';return}
  const xhr=new XMLHttpRequest();xhr.open(data?'POST':'GET',path);
  xhr.setRequestHeader('X-Upload-Token',key);xhr.timeout=timeout;xhr.responseType=name?'blob':'json';
  active=xhr;refresh();bar.value=0;msg.textContent='传输中…';
  (data?xhr.upload:xhr).onprogress=event=>{if(event.lengthComputable)bar.value=event.loaded/event.total};
  xhr.onloadend=()=>{active=null;refresh()};
  xhr.onabort=()=>msg.textContent='已取消';xhr.onerror=xhr.ontimeout=()=>msg.textContent='网络错误或超时';
  xhr.onload=()=>{
    if(xhr.status!==200||(!name&&!xhr.response?.ok)){
      msg.textContent=xhr.status===429?'请稍后重试':xhr.status===403?'配对码无效或已过期':'传输失败';return;
    }
    bar.value=1;
    if(name){
      const link=document.createElement('a');link.download=name;link.href=URL.createObjectURL(xhr.response);
      link.click();setTimeout(()=>URL.revokeObjectURL(link.href),30000);msg.textContent='已下载';
    }else if(data){selected=[];files.value='';msg.textContent='上传成功，请返回游戏确认'}
    else{
      mods.replaceChildren();msg.textContent='可下载的 Mod：'+xhr.response.mods.length;
      for(const item of xhr.response.mods){
        const button=document.createElement('button');button.textContent=item.name;
        button.onclick=()=>transfer('/api/peer/mods/download?name='+encodeURIComponent(item.name),null,item.name);
        mods.appendChild(button);
      }
    }
  };
  xhr.send(data);
}
send.onclick=()=>{const form=new FormData();for(const file of selected)form.append('files',file,file.name);transfer('/upload',form)};
get.onclick=()=>limit===512?transfer('/api/peer/mods'):transfer('/api/pull/saves.zip',null,'lwsmf_lan_saves.zip');
"#;
