//! Column order and typed row offsets are distinct. Editor labels are optional, never schema authority.

use crate::common::{bounded_read, open_regular};
use crate::{json_artifact, wolf_project, Error, Result};
use serde::Deserialize;
use serde_json::Value;
use std::path::Path;

#[derive(Debug, Default, Deserialize)]
#[serde(default)]
pub struct GameDatabase {
    pub schema: Option<String>,
    pub schema_version: Option<u32>,
    pub cdata: Option<Container>,
    pub database: Option<Container>,
    pub system: Option<Container>,
    pub game: Option<Value>,
    pub map_tree: Option<Value>,
    pub tilesets: Option<Value>,
}

#[derive(Debug, Default, Deserialize)]
#[serde(default)]
pub struct Container {
    pub types: Vec<Table>,
    pub type_count: Option<usize>,
    #[serde(skip)]
    system: bool,
}

#[derive(Debug, Default, Deserialize)]
#[serde(default)]
pub struct Table {
    pub data_id_method: i32,
    pub fields: Vec<Field>,
    pub row_count: Option<usize>,
    pub rows: Vec<Row>,
    #[serde(skip)]
    pub labels: Option<wolf_project::ProjectType>,
}

#[derive(Debug, Default, Deserialize)]
#[serde(default)]
pub struct Field {
    pub index: i32,
    pub kind: String,
    pub raw: i32,
}

#[derive(Debug, Default, Deserialize)]
#[serde(default)]
pub struct Row {
    pub numbers: Vec<i32>,
    pub strings: Vec<Option<String>>,
}

impl Field {
    pub fn is_string(&self) -> bool {
        self.kind == "str"
    }
}

impl Table {
    pub fn number(&self, row: usize, column: usize) -> Option<i32> {
        let field = self.fields.get(column)?;
        if field.is_string() {
            return None;
        }
        self.rows
            .get(row)?
            .numbers
            .get(field.index as usize)
            .copied()
    }

    pub fn text(&self, row: usize, column: usize) -> Option<&str> {
        let field = self.fields.get(column)?;
        if !field.is_string() {
            return None;
        }
        Some(
            self.rows
                .get(row)?
                .strings
                .get(field.index as usize)?
                .as_deref()
                .unwrap_or_default(),
        )
    }
}

fn normalize(label: &str) -> String {
    label
        .trim_end_matches('\0')
        .replace(['—', '―'], "-")
        .replace('　', " ")
        .trim()
        .to_owned()
}

impl Container {
    pub fn attach_project(&mut self, bytes: &[u8]) -> Result<()> {
        let mut labels = wolf_project::parse(bytes, self.types.len())?.into_iter();
        for table in &mut self.types {
            table.labels = labels.next();
        }
        Ok(())
    }

    pub fn resolve_labels(
        &self,
        mut table: usize,
        mut column: usize,
        title: &str,
        field: &str,
    ) -> (usize, usize) {
        if self.system {
            return (table, column);
        }
        let title = normalize(title);
        if !title.is_empty() {
            if let Some(index) = self.types.iter().position(|item| {
                item.labels
                    .as_ref()
                    .is_some_and(|labels| normalize(&labels.name) == title)
            }) {
                table = index;
            }
        }
        let field = normalize(field);
        if let Some(item) = self.types.get(table) {
            if let Some(labels) = item
                .labels
                .as_ref()
                .filter(|labels| !field.is_empty() && labels.fields.len() == item.fields.len())
            {
                column = labels
                    .fields
                    .iter()
                    .position(|label| normalize(label) == field)
                    .unwrap_or(column);
            }
        }
        (table, column)
    }

    fn load_project(&mut self, dir: &Path, name: &str) -> Result<()> {
        let mut path = dir.join(name);
        if !path.is_file() {
            path = std::fs::read_dir(dir)?
                .flatten()
                .find(|item| item.file_name().eq_ignore_ascii_case(name))
                .ok_or(Error::NotFound)?
                .path();
        }
        self.attach_project(&bounded_read(open_regular(&path)?, 32 * 1024 * 1024)?)
    }
}

impl GameDatabase {
    pub fn parse(bytes: &[u8]) -> Result<Self> {
        let mut database: Self =
            serde_json::from_slice(bytes).map_err(|_| Error::Invalid("database JSON"))?;
        if let Some(system) = &mut database.system {
            system.system = true;
        }
        for container in [
            &mut database.cdata,
            &mut database.database,
            &mut database.system,
        ]
        .into_iter()
        .flatten()
        {
            for table in &mut container.types {
                for field in &mut table.fields {
                    if field.raw <= 0 {
                        field.raw =
                            field
                                .index
                                .wrapping_add(if field.is_string() { 2000 } else { 1000 });
                    }
                }
            }
        }
        Ok(database)
    }

    pub fn load(path: impl AsRef<Path>, project_dir: Option<&Path>) -> Result<Self> {
        Self::load_path(path.as_ref(), project_dir)
    }

    fn load_path(path: &Path, project_dir: Option<&Path>) -> Result<Self> {
        let mut database = Self::parse(&json_artifact::read(path)?)?;
        if let Some(dir) = project_dir {
            for (item, file) in [
                (&mut database.cdata, "CDataBase.project"),
                (&mut database.database, "DataBase.project"),
                (&mut database.system, "SysDatabase.project"),
            ] {
                if let Some(container) = item {
                    let _ = container.load_project(dir, file);
                }
            }
        }
        Ok(database)
    }

    pub fn containers(&self) -> [(&'static str, &[Table]); 3] {
        [
            ("cdata", &self.cdata),
            ("database", &self.database),
            ("system", &self.system),
        ]
        .map(|(name, item)| {
            (
                name,
                item.as_ref()
                    .map_or(&[][..], |container| container.types.as_slice()),
            )
        })
    }

    pub fn has_game_metadata(&self) -> bool {
        self.game.as_ref().is_some_and(Value::is_object)
    }
    pub fn has_map_tree_metadata(&self) -> bool {
        self.map_tree.as_ref().is_some_and(Value::is_object)
    }
    pub fn has_tilesets_metadata(&self) -> bool {
        self.tilesets
            .as_ref()
            .and_then(Value::as_array)
            .is_some_and(|items| !items.is_empty())
    }

    pub fn validate(&self) -> Result<()> {
        if self
            .schema
            .as_deref()
            .is_some_and(|name| name != "wolf.database")
            || self.schema_version.is_some_and(|version| version != 1)
            || (self.cdata.is_none() && self.database.is_none() && self.system.is_none())
            || self.game.as_ref().is_some_and(|value| !value.is_object())
            || self
                .map_tree
                .as_ref()
                .is_some_and(|value| !value.is_object())
            || self
                .tilesets
                .as_ref()
                .is_some_and(|value| !value.is_array())
        {
            return Err(Error::Invalid("database schema"));
        }
        for item in [&self.cdata, &self.database, &self.system]
            .into_iter()
            .flatten()
        {
            if item
                .type_count
                .is_some_and(|count| count != item.types.len())
            {
                return Err(Error::Invalid("database type count"));
            }
            for table in &item.types {
                if table
                    .row_count
                    .is_some_and(|count| count != table.rows.len())
                {
                    return Err(Error::Invalid("database row count"));
                }
            }
        }
        Ok(())
    }
}
