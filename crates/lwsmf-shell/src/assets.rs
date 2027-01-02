use crate::{Error, Result};
use lwsmf_format::{
    astc::{self, WolfAstcHeader},
    media_pak::MediaPakReader,
};
use lwsmf_render::{AtlasEntry, PagedAtlas, RichTextCache};
use lwsmf_vfs::ModVfs;
use slotmap::SlotMap;
use std::{
    collections::{HashMap, VecDeque},
    fs::OpenOptions,
    io::Cursor,
    path::PathBuf,
    sync::Arc,
};

slotmap::new_key_type! {pub struct TextureKey;}
const MAX_BYTES: usize = 96 << 20;

enum Texture {
    Rgba(image::RgbaImage),
    Astc(WolfAstcHeader, Vec<u8>),
}
impl Texture {
    fn decode(data: Vec<u8>) -> Result<Self> {
        if data.starts_with(astc::MAGIC) {
            return Ok(Self::Astc(WolfAstcHeader::parse(&data)?, data));
        }
        let mut reader = image::ImageReader::new(Cursor::new(data)).with_guessed_format()?;
        let mut limits = image::Limits::default();
        limits.max_image_width = Some(8192);
        limits.max_image_height = Some(8192);
        limits.max_alloc = Some(MAX_BYTES as u64);
        reader.limits(limits);
        let image = reader.decode().map_err(|_| Error::Invalid("texture"))?;
        if u64::from(image.width()) * u64::from(image.height()) * 4 > MAX_BYTES as u64 {
            return Err(Error::Invalid("texture size"));
        }
        Ok(Self::Rgba(image.into_rgba8()))
    }
    fn insert(&self, atlas: &mut PagedAtlas) -> Result<AtlasEntry> {
        Ok(match self {
            Self::Rgba(image) => {
                atlas.insert_rgba8(image.width(), image.height(), image.as_raw())?
            }
            Self::Astc(header, data) => atlas.insert_astc(*header, &data[astc::HEADER_SIZE..])?,
        })
    }
}
struct Resident {
    name: String,
    texture: Texture,
    entry: AtlasEntry,
}
pub struct AssetCache {
    mods: ModVfs,
    pak: Option<MediaPakReader>,
    capacity: usize,
    textures: SlotMap<TextureKey, Resident>,
    names: HashMap<String, TextureKey>,
    lru: VecDeque<TextureKey>,
}
impl AssetCache {
    pub fn new(mods: ModVfs, pak: Option<MediaPakReader>, capacity: usize) -> Self {
        Self {
            mods,
            pak,
            capacity: capacity.clamp(1, 1024),
            textures: SlotMap::with_key(),
            names: HashMap::new(),
            lru: VecDeque::new(),
        }
    }
    pub fn audio(&mut self, name: &str) -> Result<Arc<[u8]>> {
        if let Some(key) = self.mods.resolve_audio_key(name) {
            return Ok(self.mods.read_bytes(key)?.into());
        }
        let pak = self.pak.as_mut().ok_or(Error::Invalid("audio"))?;
        if !pak
            .find(name)
            .is_some_and(|entry| entry.size <= lwsmf_vfs::MAX_ENTRY_READ_BYTES)
        {
            return Err(Error::Invalid("audio size"));
        }
        Ok(pak.read(name)?.into())
    }
    fn read(&mut self, name: &str, astc: bool) -> Result<Texture> {
        if let Some(key) = self
            .mods
            .resolve_texture_key(name)
            .or_else(|| self.mods.has_file(name).then_some(name))
        {
            return Texture::decode(self.mods.read_bytes(key)?);
        }
        let pak = self.pak.as_mut().ok_or(Error::Invalid("media pack"))?;
        if astc {
            if let Ok((header, data)) = pak.read_astc(name) {
                return Ok(Texture::Astc(header, data));
            }
        }
        Ok(Texture::Rgba(pak.read_image(name)?))
    }
    pub fn entry(&self, key: TextureKey) -> Option<&AtlasEntry> {
        self.textures.get(key).map(|item| &item.entry)
    }
    pub fn lookup(&self, name: &str) -> Option<&AtlasEntry> {
        self.entry(*self.names.get(name)?)
    }
    pub fn clear(&mut self, atlas: &mut PagedAtlas) {
        self.textures.clear();
        self.names.clear();
        self.lru.clear();
        *atlas = atlas.empty_like();
    }
    pub fn load(&mut self, name: &str, atlas: &mut PagedAtlas) -> Result<TextureKey> {
        if let Some(&key) = self.names.get(name) {
            self.lru.retain(|old| *old != key);
            self.lru.push_back(key);
            return Ok(key);
        }
        if name.len() > 1024 {
            return Err(Error::Invalid("asset name"));
        }
        let texture = self.read(name, atlas.supports_astc())?;
        if matches!(&texture,Texture::Rgba(image) if image.len()>MAX_BYTES) {
            return Err(Error::Invalid("texture size"));
        }
        let entry = texture.insert(atlas)?;
        let key = self.textures.insert(Resident {
            name: name.into(),
            texture,
            entry,
        });
        self.names.insert(name.into(), key);
        self.lru.push_back(key);
        if self.lru.len() > self.capacity || atlas.allocated_bytes() > MAX_BYTES {
            let mut compact = atlas.empty_like();
            let mut keep = 0;
            for &recent in self.lru.iter().rev().take(self.capacity) {
                let item = &mut self.textures[recent];
                item.entry = item.texture.insert(&mut compact)?;
                if compact.allocated_bytes() > MAX_BYTES {
                    break;
                }
                keep += 1;
            }
            while self.lru.len() > keep {
                let evicted = self.lru.pop_front().unwrap();
                self.names
                    .remove(&self.textures.remove(evicted).unwrap().name);
            }
            if compact.allocated_bytes() > MAX_BYTES {
                compact = atlas.empty_like();
                for &recent in self.lru.iter().rev() {
                    let item = &mut self.textures[recent];
                    item.entry = item.texture.insert(&mut compact)?;
                }
            }
            *atlas = compact;
        }
        Ok(key)
    }
}

pub struct FontLoader;
impl FontLoader {
    pub fn candidates() -> Vec<PathBuf> {
        #[cfg(windows)]
        {
            let Some(root) = std::env::var_os("SystemRoot") else {
                return Vec::new();
            };
            let fonts = PathBuf::from(root).join("Fonts");
            ["msyh.ttc", "meiryo.ttc", "msgothic.ttc"]
                .iter()
                .map(|file| fonts.join(file))
                .collect()
        }
        #[cfg(not(windows))]
        [
            "/System/Library/Fonts/PingFang.ttc",
            "/System/Library/Fonts/LanguageSupport/PingFang.ttc",
            "/System/Library/Fonts/ヒラギノ角ゴシック W3.ttc",
            "/system/fonts/NotoSansCJK-Regular.ttc",
            "/system/fonts/DroidSansFallback.ttf",
            "/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc",
            "/usr/share/fonts/noto-cjk/NotoSansCJK-Regular.ttc",
            "/usr/share/fonts/truetype/wqy/wqy-microhei.ttc",
        ]
        .iter()
        .map(PathBuf::from)
        .collect()
    }
    pub fn load(cache: &mut RichTextCache) -> bool {
        for path in Self::candidates() {
            let mut options = OpenOptions::new();
            options.read(true);
            #[cfg(windows)]
            {
                use std::os::windows::fs::OpenOptionsExt;
                options.share_mode(1);
            }
            let Ok(file) = options.open(path) else {
                continue;
            };
            if !file
                .metadata()
                .is_ok_and(|meta| meta.is_file() && (1..=128 << 20).contains(&meta.len()))
            {
                continue;
            }
            #[allow(unsafe_code)]
            // SAFETY: Only immutable OS-managed fonts are mapped read-only, never Mod files.
            let mapped = unsafe { memmap2::Mmap::map(&file) };
            if let Ok(bytes) = mapped {
                cache.load_font_bytes(bytes);
                return true;
            }
        }
        false
    }
}
