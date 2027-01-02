//! Only complete type records supply labels. An unreadable tail cannot shift labels onto later types.

use crate::{common::Reader, Error, Result};

#[derive(Debug, PartialEq, Eq)]
pub struct ProjectType {
    pub name: String,
    pub fields: Vec<String>,
}

fn name<'a>(reader: &mut Reader<'a>) -> Result<&'a str> {
    let size = reader.u32()? as usize;
    if !(1..=4096).contains(&size) {
        return Err(Error::Invalid("project label size"));
    }
    let text = reader.text(size - 1)?;
    if reader.byte()? != 0 {
        return Err(Error::Invalid("project label terminator"));
    }
    Ok(text)
}

fn count(reader: &mut Reader<'_>, limit: usize, stride: usize) -> Result<usize> {
    let value = reader.u32()? as usize;
    if value > limit || value > reader.0.len() / stride {
        return Err(Error::Invalid("project count"));
    }
    Ok(value)
}

fn skip_names(reader: &mut Reader<'_>, limit: usize) -> Result<()> {
    for _ in 0..count(reader, limit, 5)? {
        name(reader)?;
    }
    Ok(())
}

fn skip_words(reader: &mut Reader<'_>) -> Result<()> {
    let words = count(reader, usize::MAX, 4)?;
    reader.take(words * 4)?;
    Ok(())
}

fn parse_type(reader: &mut Reader<'_>) -> Result<ProjectType> {
    let title = name(reader)?;
    let mut fields = Vec::new();
    for _ in 0..count(reader, 4096, 5)? {
        fields.push(name(reader)?.to_owned());
    }
    skip_names(reader, 100_000)?;
    name(reader)?;
    let type_bytes = reader.u32()? as usize;
    reader.take(type_bytes)?;
    skip_names(reader, 100_000)?;
    for _ in 0..count(reader, 100_000, 4)? {
        skip_names(reader, 4096)?;
    }
    for _ in 0..count(reader, 100_000, 4)? {
        skip_words(reader)?;
    }
    skip_words(reader)?;
    Ok(ProjectType {
        name: title.to_owned(),
        fields,
    })
}

pub fn parse(data: &[u8], type_count: usize) -> Result<Vec<ProjectType>> {
    let mut reader = Reader(data);
    if reader.u32()? as usize != type_count {
        return Err(Error::Invalid("project type count"));
    }
    let mut types = Vec::new();
    for _ in 0..type_count {
        let Ok(record) = parse_type(&mut reader) else {
            break;
        };
        types.push(record);
    }
    Ok(types)
}
