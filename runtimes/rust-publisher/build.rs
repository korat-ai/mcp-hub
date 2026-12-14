fn main() -> Result<(), Box<dyn std::error::Error>> {
    // The RPC itself is named Connect. Disable tonic's generated convenience
    // constructor to avoid an inherent method with the same Rust name.
    tonic_prost_build::configure()
        .build_transport(false)
        .compile_protos(&["../../protocol/node-gateway.proto"], &["../../protocol"])?;
    Ok(())
}
