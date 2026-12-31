use anyhow::{Context, Result, bail, ensure};
use rusty_fuzzyfinder_engine::{
    local,
    scan::{Entry, Options, Scanner, Stage},
    search::{Kind, Query, Ranker},
};
use serde::Deserialize;
use serde_json::{Value, json};
use std::{
    io::Read,
    path::{Path, PathBuf},
    time::{Duration, Instant},
};

const PAGE: usize = 80;

struct Index {
    roots: Vec<PathBuf>,
    scanner: Scanner,
    entries: Vec<Entry>,
    cursor: usize,
    rank: Result<Ranker>,
    visible: Vec<(PathBuf, bool)>,
}

#[derive(Default)]
pub struct Engine {
    index: Option<Index>,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct Filter {
    text: String,
    include: String,
    exclude: String,
    kind: String,
    case: bool,
}

fn ranker(request: &Value) -> Result<Ranker> {
    let filter: Filter = serde_json::from_value(request.clone())?;
    ensure!(
        [&filter.text, &filter.include, &filter.exclude]
            .iter()
            .all(|s| s.chars().count() <= 256),
        "Use at most 256 characters in each search or glob field."
    );
    Ranker::new(Query {
        text: filter.text,
        include: filter.include,
        exclude: filter.exclude,
        kind: match filter.kind.as_str() {
            "Files" => Kind::Files,
            "Folders" => Kind::Folders,
            _ => Kind::All,
        },
        case: filter.case,
    })
    .map_err(anyhow::Error::msg)
}

impl Index {
    fn new(r: &Value) -> Result<Self> {
        let roots: Vec<PathBuf> = serde_json::from_value(r["roots"].clone())?;
        ensure!(roots.len() <= 32, "Choose up to 32 distinct folders.");
        for (i, root) in roots.iter().enumerate() {
            local::drive(root)?;
            ensure!(
                !roots[..i]
                    .iter()
                    .any(|p| p.as_os_str().eq_ignore_ascii_case(root.as_os_str())),
                "Duplicate folder"
            );
        }
        let options = Options {
            include_hidden: r["includeHidden"] == true,
            ignore_build: r["ignoreBuild"] != false,
            use_ignores: r["ignoreRules"] != false,
        };
        Ok(Self {
            scanner: Scanner::new(roots.clone(), options),
            roots,
            entries: vec![],
            cursor: 0,
            rank: ranker(r),
            visible: vec![],
        })
    }

    fn busy(&self) -> bool {
        self.scanner.progress.stage == Stage::Scanning || self.cursor < self.entries.len()
    }

    fn step(&mut self) {
        if self.cursor == self.entries.len()
            && let Some(entry) = self.scanner.step()
        {
            self.entries.push(entry);
        }
        if let Some(entry) = self.entries.get(self.cursor) {
            if let Ok(rank) = &mut self.rank {
                rank.add(entry);
            }
            self.cursor += 1;
        }
    }

    // Bound each pipe request so queries and Stop can interrupt a large scan or rerank.
    fn snapshot(&mut self, r: &Value) -> Value {
        let start = Instant::now();
        while self.busy() && start.elapsed() < Duration::from_millis(55) {
            self.step();
        }
        let (hits, matches, filter_error) = match &self.rank {
            Ok(rank) => (rank.results(), rank.matches, None),
            Err(error) => (vec![], 0, Some(error.to_string())),
        };
        let pages = hits.len().div_ceil(PAGE).max(1);
        let selected = if hits.is_empty() {
            None
        } else if let Some(rank) = r["rank"].as_u64() {
            Some((rank as usize).min(hits.len() - 1))
        } else if let Some(path) = r["pinned"]["relative"].as_str() {
            hits.iter().position(|hit| {
                Some((hit.entry.root + 1) as u64) == r["pinned"]["root"].as_u64()
                    && hit.entry.relative.as_ref() == path
            })
        } else {
            None
        };
        let page = selected.map_or_else(
            || (r["page"].as_u64().unwrap_or_default() as usize).min(pages - 1),
            |rank| rank / PAGE,
        );
        let p = &self.scanner.progress;
        self.visible.clear();
        let items: Vec<_> = hits
            .iter()
            .skip(page * PAGE)
            .take(PAGE)
            .map(|hit| {
                let entry = &hit.entry;
                let path = self.roots[entry.root].join(entry.relative.as_ref());
                let data = json!({"name":entry.name(),"relative":entry.relative.as_ref(),
                "directory":entry.directory,"root":entry.root+1,"path":path,"marks":hit.marks});
                self.visible.push((path, entry.directory));
                data
            })
            .collect();
        json!({
            "items":items,"page":page,"pages":pages,"shown":hits.len(),"matches":matches,
            "pageSize":PAGE,"focus":selected.map(|rank|rank%PAGE),"filterError":filter_error,
            "busy":self.busy(),"stage":format!("{:?}",p.stage),"searched":self.cursor,
            "files":p.files,"folders":p.folders,"skipped":p.skipped,"errors":p.errors,"issues":p.issues,
        })
    }
}

fn preview(path: &Path) -> Result<Value> {
    const LIMIT: usize = 32 * 1024;
    let _parents = local::parents(path)?;
    let file = local::open(path, false, true)?;
    let size = file.metadata()?.len();
    let mut data = Vec::new();
    file.take(LIMIT as u64 + 1).read_to_end(&mut data)?;
    let mut clipped = data.len() > LIMIT;
    data.truncate(LIMIT);
    let mut text = if data.starts_with(&[0xff, 0xfe]) || data.starts_with(&[0xfe, 0xff]) {
        if !data.len().is_multiple_of(2) {
            return Ok(json!({"size":size,"text":null,"clipped":clipped}));
        }
        let mut units: Vec<_> = data[2..]
            .as_chunks::<2>()
            .0
            .iter()
            .map(|pair| {
                if data[0] == 0xff {
                    u16::from_le_bytes(*pair)
                } else {
                    u16::from_be_bytes(*pair)
                }
            })
            .collect();
        if clipped && units.last().is_some_and(|u| (0xd800..=0xdbff).contains(u)) {
            units.pop();
        }
        String::from_utf16(&units).ok()
    } else {
        let bytes = data.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(&data);
        match std::str::from_utf8(bytes) {
            Ok(text) => Some(text.to_owned()),
            Err(e) if clipped && e.error_len().is_none() => {
                Some(std::str::from_utf8(&bytes[..e.valid_up_to()])?.to_owned())
            }
            _ => None,
        }
    }
    .filter(|s| {
        !s.chars()
            .any(|c| c.is_control() && !matches!(c, '\n' | '\r' | '\t'))
    });
    if let Some(s) = &mut text {
        if let Some((end, _)) = s.match_indices('\n').nth(239)
            && end + 1 < s.len()
        {
            s.truncate(end);
            clipped = true;
        }
        s.retain(|c| !matches!(c,'\u{202a}'..='\u{202e}'|'\u{2066}'..='\u{2069}'));
    }
    Ok(json!({"size":size,"text":text,"clipped":clipped}))
}

impl Engine {
    pub fn handle(&mut self, r: &Value) -> Result<Value> {
        let op = r["op"].as_str().context("A command is required")?;
        if op == "check" {
            let folders: Vec<PathBuf> = serde_json::from_value(r["paths"].clone())?;
            ensure!(
                (1..=32).contains(&folders.len()),
                "Choose between 1 and 32 local folders."
            );
            let mut roots: Vec<PathBuf> = match r.get("existing") {
                Some(paths) => serde_json::from_value(paths.clone())?,
                None => vec![],
            };
            let previous = roots.len();
            for folder in folders {
                let text = folder.to_str().context("Choose a Unicode folder path.")?;
                ensure!(
                    text.encode_utf16().count() <= 4096
                        && !text.chars().any(char::is_control)
                        && !text.contains('/')
                        && !text.split('\\').any(|part| matches!(part, "." | "..")),
                    "Use full, unambiguous folder paths of at most 4,096 characters."
                );
                let _parents =
                    local::parents(&folder).with_context(|| folder.display().to_string())?;
                local::open(&folder, true, false).with_context(|| folder.display().to_string())?;
                if !roots
                    .iter()
                    .any(|p| p == &folder || p.as_os_str().eq_ignore_ascii_case(folder.as_os_str()))
                {
                    roots.push(folder);
                }
            }
            ensure!(roots.len() <= 32, "Choose up to 32 distinct folders.");
            ensure!(
                roots.len() > previous,
                "Choose a folder not already in the index."
            );
            return Ok(json!(&roots[previous..]));
        }
        if op == "index" {
            self.index = Some(Index::new(r)?);
        }
        let index = self.index.as_mut().context("Choose a folder first")?;
        match op {
            "index" | "poll" => {}
            "find" => {
                index.rank = ranker(r);
                index.cursor = 0;
            }
            "stop" => {
                if index.scanner.progress.stage == Stage::Scanning {
                    index.scanner.finish(Stage::Cancelled);
                }
            }
            "preview" | "reveal" => {
                let path = r["path"].as_str().context("Choose a match")?;
                let (path, directory) = index
                    .visible
                    .iter()
                    .find(|(p, _)| p.to_str() == Some(path))
                    .context("Results changed. Choose a current match.")?;
                if op == "preview" {
                    ensure!(!directory, "Choose a file for preview");
                    return preview(path);
                }
                local::reveal(path, *directory)?;
                return Ok(json!(true));
            }
            _ => bail!("Unknown Fuzzy Finder command"),
        }
        Ok(index.snapshot(r))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    fn finish(engine: &mut Engine, request: Value) -> Result<Value> {
        let mut data = engine.handle(&request)?;
        while data["busy"] == true {
            data = engine.handle(&json!({"op":"poll"}))?;
        }
        Ok(data)
    }

    #[test]
    fn rescore_partial_index_without_reading_new_files() -> Result<()> {
        let dir = tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR"))?;
        fs::write(dir.path().join("report.txt"), b"hello")?;
        fs::write(dir.path().join("ignore.tmp"), b"ignored")?;
        fs::write(dir.path().join(".ignore"), "*.tmp")?;
        let mut engine = Engine::default();
        let data = finish(&mut engine, json!({"op":"index","roots":[dir.path()]}))?;
        assert_eq!(data["files"], 1);
        fs::write(dir.path().join("rpt.txt"), "late")?;
        let data = finish(
            &mut engine,
            json!({"op":"find","text":"rpt","include":"*.txt"}),
        )?;
        assert_eq!(data["matches"], 1);
        assert_eq!(data["items"][0]["name"], "report.txt");
        let matched: String = data["items"][0]["marks"]
            .as_array()
            .unwrap()
            .iter()
            .map(|index| {
                "report.txt"
                    .chars()
                    .nth(index.as_u64().unwrap() as usize)
                    .unwrap()
            })
            .collect();
        assert_eq!(matched, "rpt");
        let invalid = engine.handle(&json!({"op":"find","exclude":"["}))?;
        assert!(invalid["filterError"].is_string());
        let valid = finish(&mut engine, json!({"op":"find","text":"rpt"}))?;
        assert_eq!(valid["matches"], 1);
        assert_eq!(valid["items"][0]["name"], "report.txt");
        Ok(())
    }

    #[test]
    fn ranks_and_pinned_results_span_pages_and_keep_root_identity() -> Result<()> {
        let root = tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR"))?;
        let a = root.path().join("first");
        let b = root.path().join("second");
        fs::create_dir(&a)?;
        fs::create_dir(&b)?;
        for i in 0..PAGE + 2 {
            fs::write(a.join(format!("{i:03}.txt")), b"")?;
        }
        fs::write(b.join("999.txt"), b"")?;
        let mut engine = Engine::default();
        assert_eq!(
            engine.handle(&json!({"op":"check","paths":[a,b],"existing":[a]}))?,
            json!([b])
        );
        assert!(
            engine
                .handle(&json!({"op":"check","paths":vec![&a;33]}))
                .is_err()
        );
        assert!(
            engine
                .handle(&json!({"op":"check","paths":[a,b.join("999.txt")]}))
                .is_err()
        );
        finish(&mut engine, json!({"op":"index","roots":[a,b]}))?;
        let end = engine.handle(&json!({"op":"poll","rank":99999}))?;
        assert_eq!(end["page"], 1);
        assert_eq!(end["focus"], 2);
        assert_eq!(end["items"][2]["name"], "999.txt");
        let selected =
            engine.handle(&json!({"op":"poll","pinned":{"root":2,"relative":"999.txt"}}))?;
        assert_eq!(selected["page"], 1);
        assert_eq!(selected["focus"], 2);
        assert!(
            engine.handle(&json!({"op":"poll","pinned":{"root":1,"relative":"999.txt"}}))?["focus"]
                .is_null()
        );
        Ok(())
    }

    #[test]
    fn preview_only_visible_regular_text_with_size_and_line_bounds() -> Result<()> {
        let dir = tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR"))?;
        let path = dir.path().join("notes.txt");
        fs::write(&path, "hello\n".repeat(250))?;
        let mut engine = Engine::default();
        finish(&mut engine, json!({"op":"index","roots":[dir.path()]}))?;
        let request = json!({"op":"preview","path":path});
        let sample = engine.handle(&request)?;
        assert_eq!(sample["text"].as_str().unwrap().lines().count(), 240);
        assert_eq!(sample["clipped"], true);
        fs::write(&path, b"\0binary")?;
        assert!(engine.handle(&request)?["text"].is_null());
        finish(&mut engine, json!({"op":"find","text":"other"}))?;
        assert!(engine.handle(&request).is_err());
        assert!(
            engine
                .handle(&json!({"op":"index","roots":[r"\\host\share"]}))
                .is_err()
        );
        Ok(())
    }
}
