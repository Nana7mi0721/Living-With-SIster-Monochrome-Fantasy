//! Script query options, editor key bits, host masks and returned codes
//! are distinct encodings. Device coordinates must not pass through key masks.

pub struct KeyCodes;

impl KeyCodes {
    pub const OK: u32 = 1;
    pub const CANCEL: u32 = 2;
    pub const SUB: u32 = 4;
    pub const PAUSE: u32 = 8;
    pub const UP: u32 = 16;
    pub const DOWN: u32 = 32;
    pub const LEFT: u32 = 64;
    pub const RIGHT: u32 = 128;
    pub const UNKNOWN8: u32 = 256;
    pub const UNKNOWN9: u32 = 512;
    pub const DIRECTIONS: u32 = 0xf0;
    pub const ALL_KEYS: u32 = 0x3ff;
    pub const MOUSE_LEFT: u32 = 1;
    pub const MOUSE_RIGHT: u32 = 2;
    pub const MOUSE_MIDDLE: u32 = 4;
    pub const DEVICE_BASIC: u32 = 0;
    pub const DEVICE_KEYBOARD: u32 = 1;
    pub const DEVICE_PAD: u32 = 2;
    pub const DEVICE_MOUSE: u32 = 3;
    pub const CODE_NONE: i32 = 0;
    pub const CODE_OK: i32 = 10;
    pub const CODE_CANCEL: i32 = 11;
    pub const CODE_SUB: i32 = 12;
    pub const CODE_DOWN: i32 = 2;
    pub const CODE_LEFT: i32 = 4;
    pub const CODE_RIGHT: i32 = 6;
    pub const CODE_UP: i32 = 8;
    pub const CODE_DOWN_LEFT: i32 = 1;
    pub const CODE_DOWN_RIGHT: i32 = 3;
    pub const CODE_UP_LEFT: i32 = 7;
    pub const CODE_UP_RIGHT: i32 = 9;
    pub const CODE_MOUSE_LEFT: i32 = 20;
    pub const CODE_MOUSE_RIGHT: i32 = 21;
    pub const CODE_MOUSE_MIDDLE: i32 = 22;
    pub fn device_of(mask: u32) -> u32 {
        (mask >> 8) & 15
    }
    pub fn bits_for_code(code: i32) -> u32 {
        match code {
            10 => Self::OK,
            11 => Self::CANCEL,
            12 => Self::SUB,
            13 => Self::PAUSE,
            2 => Self::DOWN,
            4 => Self::LEFT,
            6 => Self::RIGHT,
            8 => Self::UP,
            1 => Self::DOWN | Self::LEFT,
            3 => Self::DOWN | Self::RIGHT,
            7 => Self::UP | Self::LEFT,
            9 => Self::UP | Self::RIGHT,
            _ => 0,
        }
    }
    pub fn code(held: u32) -> i32 {
        [10, 11, 12, 13, 7, 9, 1, 3, 8, 2, 4, 6]
            .into_iter()
            .find(|&code| {
                let bits = Self::bits_for_code(code);
                held & bits == bits
            })
            .unwrap_or(0)
    }
    pub fn mask_touches_known_key(mask: u32) -> bool {
        mask & Self::ALL_KEYS != 0
    }
    pub fn from_wolf_bits(bits: u32) -> u32 {
        (bits & 15) | ((bits & 0x70) << 1) | ((bits & 0x80) >> 3)
    }
    fn accepted_wolf_mask(query: u32) -> u32 {
        let dirs = match query & 15 {
            1 | 2 => 0xf0,
            3 => 0x80,
            4 => 0x10,
            5 => 0x20,
            6 => 0x40,
            7 => 0x90,
            8 => 0x60,
            _ => 0,
        };
        dirs | ((query >> 4) & 7)
    }
    pub fn accepts_wolf_bits(query: u32, bits: u32) -> bool {
        Self::device_of(query) == 0 && Self::accepted_wolf_mask(query) & bits != 0
    }
    pub fn accepted_host_mask(query: u32) -> u32 {
        let mask = Self::from_wolf_bits(Self::accepted_wolf_mask(query));
        if Self::device_of(query) != 0 || mask == 0 {
            Self::ALL_KEYS
        } else {
            mask
        }
    }
    pub fn evaluate_poll(
        mask: u32,
        held: u32,
        auto_keys: u32,
        mouse_buttons: u32,
        mouse_x: i32,
        mouse_y: i32,
        wheel: i32,
    ) -> (i32, bool) {
        let code = match Self::device_of(mask) {
            Self::DEVICE_BASIC => {
                let auto = if mask == 0 || Self::accepts_wolf_bits(mask, auto_keys) {
                    Self::from_wolf_bits(auto_keys)
                } else {
                    0
                };
                Self::code((held | auto) & Self::accepted_host_mask(mask))
            }
            Self::DEVICE_MOUSE => match mask & 15 {
                1 => mouse_x.max(0),
                2 => mouse_y.max(0),
                3 => return (wheel, wheel != 0),
                0 => match (mask >> 4) & mouse_buttons & 7 {
                    0 => 0,
                    buttons => 20 + buttons.trailing_zeros() as i32,
                },
                _ => 0,
            },
            _ => 0,
        };
        (code, false)
    }
}
