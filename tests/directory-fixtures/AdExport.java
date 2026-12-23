import com.unboundid.ldap.listener.InMemoryDirectoryServer;
import com.unboundid.ldap.listener.InMemoryDirectoryServerConfig;
import com.unboundid.ldap.sdk.Attribute;
import com.unboundid.ldap.sdk.Entry;
import com.unboundid.ldif.LDIFWriter;

import java.nio.file.Files;
import java.nio.file.Path;
import java.util.HexFormat;
import java.util.List;

public class AdExport {
    private static final String BASE = "DC=example,DC=test";
    private static final String PEOPLE = "OU=People," + BASE;
    private static final String GROUPS = "OU=Groups," + BASE;
    private static final String ANNA = "CN=Anna," + PEOPLE;
    private static final String BEATRIZ = "CN=BeatrizCustomerOperationsSpecialist," + PEOPLE;
    private static final String READERS = "CN=ReleaseReaders," + GROUPS;

    public static void main(String[] args) throws Exception {
        if (args.length != 1) {
            throw new IllegalArgumentException("Expected one LDIF output path");
        }

        var config = new InMemoryDirectoryServerConfig(BASE);
        config.setSchema(null);
        config.setGenerateOperationalAttributes(false);

        // Direct, in-process SDK operations. No LDAP listener or network connection is started.
        try (var directory = new InMemoryDirectoryServer(config)) {
            if (directory.getListenPort() != -1) {
                throw new IllegalStateException("Unexpected listening socket");
            }

            directory.add(new Entry(BASE,
                    new Attribute("objectClass", "top", "domain"),
                    new Attribute("dc", "example")));
            directory.add(new Entry(PEOPLE,
                    new Attribute("objectClass", "top", "organizationalUnit"),
                    new Attribute("ou", "People")));
            directory.add(new Entry(GROUPS,
                    new Attribute("objectClass", "top", "organizationalUnit"),
                    new Attribute("ou", "Groups")));

            directory.add(new Entry(ANNA,
                    new Attribute("objectClass", "top", "person", "organizationalPerson", "user"),
                    new Attribute("cn", "Anna"),
                    // 00112233-4455-6677-8899-aabbccddeeff in AD byte order.
                    new Attribute("objectGUID", HexFormat.of().parseHex("33221100554477668899aabbccddeeff")),
                    new Attribute("userAccountControl", "512"),
                    new Attribute("department", "Operación")));
            directory.add(new Entry(BEATRIZ,
                    new Attribute("objectClass", "top", "person", "organizationalPerson", "user"),
                    new Attribute("cn", "BeatrizCustomerOperationsSpecialist"),
                    // 10213243-5465-7687-98a9-bacbdcedfe0f in AD byte order.
                    new Attribute("objectGUID", HexFormat.of().parseHex("433221106554877698a9bacbdcedfe0f")),
                    new Attribute("userAccountControl", "514")));
            directory.add(new Entry(READERS,
                    new Attribute("objectClass", "top", "group"),
                    new Attribute("cn", "ReleaseReaders"),
                    // fedcba98-7654-3210-abcd-ef0123456789 in AD byte order.
                    new Attribute("objectGUID", HexFormat.of().parseHex("98badcfe54761032abcdef0123456789")),
                    new Attribute("member", ANNA, BEATRIZ)));

            try (var writer = new LDIFWriter(Files.newOutputStream(Path.of(args[0])))) {
                writer.setWrapColumn(56);
                for (var dn : List.of(ANNA, BEATRIZ, READERS)) {
                    writer.writeEntry(directory.getEntry(dn, "objectClass", "cn", "objectGUID",
                            "userAccountControl", "department", "member"));
                }
            }
        }
    }
}
