//! 형식 문서 10절의 예시 지시 파일을 그대로 받아들이는지 확인합니다.

use astercache_resident::plan::parse;

#[test]
fn the_format_doc_example_is_accepted() {
    let plan = parse(include_bytes!("data/plan_v2_example.json")).expect("example plan must parse");
    assert_eq!(plan.generation, 7);
    assert!(!plan.games.is_empty());
}
