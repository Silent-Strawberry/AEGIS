//! Incorpora nell'eseguibile Windows l'icona di AEGIS e le informazioni di versione (aegis.rc).
//! Su altri sistemi operativi non fa nulla.

fn main() {
    println!("cargo:rerun-if-changed=aegis.rc");
    println!("cargo:rerun-if-changed=assets/aegis.ico");
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref() == Ok("windows") {
        embed_resource::compile("aegis.rc", embed_resource::NONE);
    }
}
